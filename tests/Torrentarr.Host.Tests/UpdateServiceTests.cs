using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Torrentarr.Core.Configuration;
using Torrentarr.Host;
using Xunit;

namespace Torrentarr.Host.Tests;

public class UpdateServiceTests
{

    [Fact]
    public async Task ReleaseCheckRefreshesImmediatelyWhenChannelChanges()
    {
        var config = new TorrentarrConfig();
        config.Settings.AutoUpdateChannel = "latest";
        var channels = new List<string>();
        var service = new UpdateService(NullLogger<UpdateService>.Instance, config)
        {
            ReleaseFetcher = (_, channel, _) =>
            {
                channels.Add(channel);
                return Task.FromResult<Newtonsoft.Json.Linq.JObject?>(new() { ["tag_name"] = "v100.0.0" });
            }
        };
        await service.CheckForUpdateAsync();
        await service.CheckForUpdateAsync();
        config.Settings.AutoUpdateChannel = "stable";
        await service.CheckForUpdateAsync();
        channels.Should().Equal("latest", "stable");
    }

    [Fact]
    public async Task CancelledRefreshPreservesLastSuccessfulMetadataAndDoesNotReportAnIssue()
    {
        var config = new TorrentarrConfig(); config.Settings.AutoUpdateChannel = "latest";
        var issues = new Moq.Mock<Torrentarr.Core.Services.IOperationalIssueReporter>();
        var service = new UpdateService(NullLogger<UpdateService>.Instance, config, issues: issues.Object)
        {
            ReleaseFetcher = (_, _, _) => Task.FromResult<Newtonsoft.Json.Linq.JObject?>(new() { ["tag_name"] = "v100.0.0" })
        };
        await service.CheckForUpdateAsync();
        var before = System.Text.Json.JsonSerializer.Serialize(service.BuildMetaResponse());
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.ReleaseFetcher = async (_, _, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return null;
        };
        var refresh = service.CheckForUpdateAsync(forceRefresh: true, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5)); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refresh);
        System.Text.Json.JsonSerializer.Serialize(service.BuildMetaResponse()).Should().Be(before);
        System.Text.Json.JsonSerializer.SerializeToElement(service.BuildMetaResponse()).GetProperty("error").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
        issues.Verify(i => i.ReportAsync(Moq.It.IsAny<Torrentarr.Core.Services.OperationalIssueReport>(), Moq.It.IsAny<CancellationToken>()), Moq.Times.Never);
        service.ReleaseFetcher = (_, _, _) => Task.FromResult<Newtonsoft.Json.Linq.JObject?>(new() { ["tag_name"] = "v101.0.0" });
        await service.CheckForUpdateAsync(forceRefresh: true);
        System.Text.Json.JsonSerializer.SerializeToElement(service.BuildMetaResponse()).GetProperty("latest_version").GetString().Should().Be("101.0.0");
    }

    private sealed class ManualCheckClock : TimeProvider
    {
        private DateTimeOffset _time = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _time;
        public void AdvanceMinutes(int minutes) => _time = _time.AddMinutes(minutes);
    }

    [Fact]
    public async Task GenuineUpdateFailuresRetryWithBackoffAndResolveOnlyOnSuccess()
    {
        var config = new TorrentarrConfig(); config.Settings.AutoUpdateChannel = "latest";
        var clock = new ManualCheckClock(); var calls = 0;
        var issues = new Moq.Mock<Torrentarr.Core.Services.IOperationalIssueReporter>();
        var service = new UpdateService(NullLogger<UpdateService>.Instance, config, issues: issues.Object)
        {
            CheckClock = clock,
            ReleaseFetcher = (_, _, _) => ++calls switch
            {
                1 => Task.FromResult<Newtonsoft.Json.Linq.JObject?>(new() { ["tag_name"] = "v100.0.0" }),
                2 => Task.FromException<Newtonsoft.Json.Linq.JObject?>(new IOException("fixture unavailable")),
                3 => Task.FromResult<Newtonsoft.Json.Linq.JObject?>(null),
                _ => Task.FromResult<Newtonsoft.Json.Linq.JObject?>(new() { ["tag_name"] = "v101.0.0" })
            }
        };
        await service.CheckForUpdateAsync();
        await service.CheckForUpdateAsync(forceRefresh: true);
        await service.CheckForUpdateAsync(); calls.Should().Be(2);
        clock.AdvanceMinutes(1); await service.CheckForUpdateAsync(); calls.Should().Be(3);
        clock.AdvanceMinutes(1); await service.CheckForUpdateAsync(); calls.Should().Be(3);
        clock.AdvanceMinutes(1); await service.CheckForUpdateAsync(); calls.Should().Be(4);
        var metadata = System.Text.Json.JsonSerializer.SerializeToElement(service.BuildMetaResponse());
        metadata.GetProperty("latest_version").GetString().Should().Be("101.0.0");
        metadata.GetProperty("error").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
        issues.Verify(i => i.ReportAsync(Moq.It.Is<Torrentarr.Core.Services.OperationalIssueReport>(r => r.Code == "update.check"), Moq.It.IsAny<CancellationToken>()), Moq.Times.Exactly(2));
        issues.Verify(i => i.ResolveAsync(Moq.It.Is<Torrentarr.Core.Services.OperationalIssueReport>(r => r.Code == "update.check"), Moq.It.IsAny<CancellationToken>()), Moq.Times.Exactly(2));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task MetadataDoesNotAttributePreviousChannelToQueuedRefresh(bool previousFailed, bool withWebUi)
    {
        var config = new TorrentarrConfig();
        config.Settings.AutoUpdateChannel = "latest";
        var stableStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stableRelease = new TaskCompletionSource<Newtonsoft.Json.Linq.JObject?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new UpdateService(NullLogger<UpdateService>.Instance, config)
        {
            ReleaseFetcher = (_, channel, _) =>
            {
                if (channel == "latest")
                    return previousFailed ? Task.FromException<Newtonsoft.Json.Linq.JObject?>(new IOException("Previous channel failed"))
                        : Task.FromResult<Newtonsoft.Json.Linq.JObject?>(new() { ["tag_name"] = "v100.0.0", ["body"] = "Latest notes", ["html_url"] = "https://example.test/latest" });
                stableStarted.TrySetResult();
                return stableRelease.Task;
            }
        };
        System.Text.Json.JsonElement Meta() => System.Text.Json.JsonSerializer.SerializeToElement(service.BuildMetaResponse(withWebUi ? config.WebUI : null));
        await service.CheckForUpdateAsync();
        var latest = Meta();
        latest.GetProperty("latest_version").GetString().Should().Be(previousFailed ? null : "100.0.0");
        latest.GetProperty("error").GetString().Should().Be(previousFailed ? "Previous channel failed" : null);
        latest.GetProperty("last_checked").GetString().Should().NotBeNull();
        Meta().GetRawText().Should().Be(latest.GetRawText(), "same-channel cached metadata should remain visible");

        config.Settings.AutoUpdateChannel = "stable";
        var refresh = service.CheckForUpdateAsync();
        try
        {
            await stableStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var pending = Meta();
            pending.GetProperty("update_channel").GetString().Should().Be("stable");
            pending.GetProperty("update_available").GetBoolean().Should().BeFalse();
            foreach (var field in new[] { "latest_version", "changelog", "changelog_url", "last_checked", "error", "binary_download_error", "auto_update_error", "binary_download_url", "worker_download_url" })
                pending.GetProperty(field).ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null, $"{field} belongs to the previous channel");
        }
        finally
        {
            stableRelease.TrySetResult(new() { ["tag_name"] = "v99.0.0", ["body"] = "Stable notes", ["html_url"] = "https://example.test/stable" });
            await refresh;
        }
        var stable = Meta();
        stable.GetProperty("latest_version").GetString().Should().Be("99.0.0");
        stable.GetProperty("update_available").GetBoolean().Should().BeTrue();
        stable.GetProperty("changelog").GetString().Should().Be("Stable notes");
        stable.GetProperty("last_checked").GetString().Should().NotBeNull();
        stable.GetProperty("error").GetString().Should().BeNull();
    }

    [Theory]
    [InlineData(false, "host-size")]
    [InlineData(true, "worker-size")]
    [InlineData(false, "host-digest")]
    [InlineData(true, "worker-digest")]
    public void MetadataDistinguishesManualDownloadFromVerifiedAutomaticApply(bool withWebUi, string missing)
    {
        var config = new TorrentarrConfig();
        config.Settings.AutoUpdateChannel = "latest";
        var service = new UpdateService(NullLogger<UpdateService>.Instance, config);
        var platform = OperatingSystem.IsWindows() ? System.Runtime.InteropServices.OSPlatform.Windows
            : OperatingSystem.IsMacOS() ? System.Runtime.InteropServices.OSPlatform.OSX : System.Runtime.InteropServices.OSPlatform.Linux;
        var pattern = UpdateService.GetAssetPattern(platform, System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture);
        var digest = "sha256:" + new string('a', 64);
        var host = new Newtonsoft.Json.Linq.JObject
        {
            ["name"] = "torrentarr-" + pattern,
            ["browser_download_url"] = "https://example.test/host",
            ["size"] = missing == "host-size" ? 0 : 10,
            ["digest"] = missing == "host-digest" ? "invalid" : digest
        };
        var worker = new Newtonsoft.Json.Linq.JObject
        {
            ["name"] = "torrentarr-workers-" + pattern.Replace("macos-", "osx-"),
            ["browser_download_url"] = "https://example.test/worker",
            ["size"] = missing == "worker-size" ? 0 : 10,
            ["digest"] = missing == "worker-digest" ? null : digest
        };
        var release = new Newtonsoft.Json.Linq.JObject { ["tag_name"] = "v100.0.0", ["assets"] = new Newtonsoft.Json.Linq.JArray(host, worker) };
        service.ApplyReleaseMetadata(release, "0.0.0", pattern, "latest", allowBinary: true);
        System.Text.Json.JsonElement Meta() => System.Text.Json.JsonSerializer.SerializeToElement(service.BuildMetaResponse(withWebUi ? config.WebUI : null));
        var meta = Meta();
        meta.GetProperty("auto_update_error").GetString().Should().Contain("SHA-256");
        service.CanAutomaticallyApplyAvailableUpdate().Should().BeFalse();
        meta.GetProperty("binary_download_url").GetString().Should().Be("https://example.test/host");
        meta.GetProperty("worker_download_url").GetString().Should().Be("https://example.test/worker");
        meta.GetProperty("binary_download_error").GetString().Should().BeNull();
        meta.GetProperty("auto_update_supported").GetBoolean().Should().Be(service.CanApplyBinaries);
        host["size"] = worker["size"] = 10;
        host["digest"] = worker["digest"] = digest;
        service.ApplyReleaseMetadata(release, "0.0.0", pattern, "latest", allowBinary: true);
        Meta().GetProperty("auto_update_error").GetString().Should().BeNull();
        service.CanAutomaticallyApplyAvailableUpdate().Should().Be(service.CanApplyBinaries);
        config.Settings.AutoUpdateChannel = "stable";
        service.CanAutomaticallyApplyAvailableUpdate().Should().BeFalse();
    }

    [Theory]
    [InlineData("stable", "v7.1.0-1", "7.1.0-2", false)]
    [InlineData("stable", "v7.1.0-1", "7.1.0-1", false)]
    [InlineData("latest", "v7.1.0-3", "7.1.0-2", true)]
    [InlineData("latest", "v6.9.9", "7.1.0", false)]
    [InlineData("latest", null, "7.1.0", false)]
    [InlineData("latest", "invalid-version", "7.1.0", false)]
    public void NativeApplyAdmissionRequiresNewerReleaseEvenWithVerifiedBinaryAssets(string channel, string? tag, string current, bool expected)
    {
        var config = new TorrentarrConfig();
        config.Settings.AutoUpdateChannel = channel;
        var service = new UpdateService(NullLogger<UpdateService>.Instance, config);
        var pattern = NativeUpdatePattern();
        service.ApplyReleaseMetadata(VerifiedRelease(tag, pattern), current, pattern, channel, allowBinary: true);
        service.AssetsForChannel(channel)!.CanVerify.Should().BeTrue();
        var meta = System.Text.Json.JsonSerializer.SerializeToElement(service.BuildMetaResponse());
        meta.GetProperty("update_available").GetBoolean().Should().Be(expected);
        meta.GetProperty("binary_download_url").GetString().Should().NotBeNull(); // Manual download remains available.

        // This is the synchronous claim gate used by ApplyUpdateAsync for native installs.
        // Never start the background download or executable replacement in a test.
        var claimed = service.TryClaimAvailableUpdate();
        (claimed != null).Should().Be(expected);
        service.ApplyState.InProgress.Should().Be(expected);
        if (!expected)
        {
            service.ApplyState.LastResult.Should().Be("error");
            service.ApplyState.LastError.Should().Contain("newer");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeApplyAdmissionRefusesAbsentOrUnverifiableMetadata(bool unverified)
    {
        var config = new TorrentarrConfig();
        config.Settings.AutoUpdateChannel = "latest";
        var service = new UpdateService(NullLogger<UpdateService>.Instance, config);
        if (unverified)
        {
            var pattern = NativeUpdatePattern();
            var release = VerifiedRelease("v7.2.0-1", pattern);
            release["assets"]![0]!["digest"] = null;
            service.ApplyReleaseMetadata(release, "7.1.0", pattern, "latest", allowBinary: true);
        }
        service.TryClaimAvailableUpdate().Should().BeNull();
        service.ApplyState.InProgress.Should().BeFalse();
        service.ApplyState.LastError.Should().Contain(unverified ? "SHA-256" : "run update check first");
    }

    [Fact]
    public void NativeApplyAdmissionRefusesSupersededChannelSnapshotThenRecovers()
    {
        var config = new TorrentarrConfig();
        config.Settings.AutoUpdateChannel = "latest";
        config.Apply(config, 1);
        var service = new UpdateService(NullLogger<UpdateService>.Instance, config);
        var pattern = NativeUpdatePattern();
        service.ApplyReleaseMetadata(VerifiedRelease("v7.1.0-3", pattern), "7.1.0-2", pattern, "latest", allowBinary: true);

        using (config.BeginOperation())
        {
            // Simulate a manual POST having observed the old channel, while a config save switches it.
            var replacement = new TorrentarrConfig();
            replacement.Settings.AutoUpdateChannel = "stable";
            config.Apply(replacement, 2);
            service.TryClaimAvailableUpdate().Should().BeNull();
            service.ApplyState.InProgress.Should().BeFalse();
        }

        // Old channel metadata can't become a current stable claim.
        service.TryClaimAvailableUpdate().Should().BeNull();
        service.ApplyState.InProgress.Should().BeFalse();
        // A fresh stable version newer than the running build can be claimed normally.
        service.ApplyReleaseMetadata(VerifiedRelease("v7.2.0-1", pattern), "7.1.0-2", pattern, "stable", allowBinary: true);
        service.TryClaimAvailableUpdate()!.Channel.Should().Be("stable");
        service.ApplyState.InProgress.Should().BeTrue();
    }

    [Fact]
    public void NativeApplyAdmissionChecksPublishedRevisionBeforeClaiming()
    {
        var directory = Directory.CreateTempSubdirectory("torrentarr-update-admission-");
        try
        {
            var config = new TorrentarrConfig();
            config.Settings.AutoUpdateChannel = "latest";
            config.Apply(config, 1);
            config.BindPublicationPath(Path.Combine(directory.FullName, "config.toml"));
            var published = Path.Combine(directory.FullName, "active-config.json");
            var service = new UpdateService(NullLogger<UpdateService>.Instance, config);
            var pattern = NativeUpdatePattern();
            service.ApplyReleaseMetadata(VerifiedRelease("v7.2.0-1", pattern), "7.1.0", pattern, "latest", allowBinary: true);

            // Publication already changed on disk but the worker's in-memory snapshot is still older.
            File.WriteAllText(published, """{"Revision":2}""");
            service.TryClaimAvailableUpdate().Should().BeNull();
            service.ApplyState.InProgress.Should().BeFalse();
            service.ApplyState.LastError.Should().Contain("configuration changed");

            // The currently published configuration and its verified newer release are admissible.
            config.Apply(config, 2);
            service.TryClaimAvailableUpdate()!.Channel.Should().Be("latest");
            service.ApplyState.InProgress.Should().BeTrue();
        }
        finally { directory.Delete(recursive: true); }
    }

    private static string NativeUpdatePattern()
    {
        var platform = OperatingSystem.IsWindows() ? System.Runtime.InteropServices.OSPlatform.Windows
            : OperatingSystem.IsMacOS() ? System.Runtime.InteropServices.OSPlatform.OSX : System.Runtime.InteropServices.OSPlatform.Linux;
        return UpdateService.GetAssetPattern(platform, System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture);
    }

    private static Newtonsoft.Json.Linq.JObject VerifiedRelease(string? tag, string pattern)
    {
        var digest = "sha256:" + new string('a', 64);
        var release = new Newtonsoft.Json.Linq.JObject
        {
            ["assets"] = new Newtonsoft.Json.Linq.JArray(
                new Newtonsoft.Json.Linq.JObject
                {
                    ["name"] = "torrentarr-" + pattern,
                    ["browser_download_url"] = "https://example.test/host",
                    ["size"] = 10,
                    ["digest"] = digest
                },
                new Newtonsoft.Json.Linq.JObject
                {
                    ["name"] = "torrentarr-workers-" + pattern.Replace("macos-", "osx-"),
                    ["browser_download_url"] = "https://example.test/worker",
                    ["size"] = 10,
                    ["digest"] = digest
                })
        };
        if (tag != null) release["tag_name"] = tag;
        return release;
    }

    [Fact]
    public async Task ReleaseDownloadsRemainPairedWhenMetadataRefreshesBetweenRequests()
    {
        var service = new UpdateService(NullLogger<UpdateService>.Instance, new TorrentarrConfig());
        var platform = OperatingSystem.IsWindows() ? System.Runtime.InteropServices.OSPlatform.Windows
            : OperatingSystem.IsMacOS() ? System.Runtime.InteropServices.OSPlatform.OSX : System.Runtime.InteropServices.OSPlatform.Linux;
        var pattern = UpdateService.GetAssetPattern(platform, System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture);
        Newtonsoft.Json.Linq.JObject Release(string version) => new()
        {
            ["tag_name"] = version,
            ["assets"] = new Newtonsoft.Json.Linq.JArray(
                new Newtonsoft.Json.Linq.JObject { ["name"] = "torrentarr-" + pattern, ["browser_download_url"] = "https://example.test/" + version + "/host" },
                new Newtonsoft.Json.Linq.JObject { ["name"] = "torrentarr-workers-" + pattern.Replace("macos-", "osx-"), ["browser_download_url"] = "https://example.test/" + version + "/worker" })
        };
        service.ApplyReleaseMetadata(Release("1.0.0"), "0.0.0", pattern, "latest", allowBinary: true);
        var applying = service.AssetsForChannel("latest")!;
        service.AssetsForChannel("stable").Should().BeNull();
        var requested = new List<string>();
        using var http = new HttpClient(new DownloadHandler(uri =>
        {
            requested.Add(uri.AbsolutePath);
            if (requested.Count == 1)
                service.ApplyReleaseMetadata(Release("2.0.0"), "0.0.0", pattern, "stable", allowBinary: true);
        }));
        var directory = Directory.CreateTempSubdirectory("torrentarr-update-");
        try
        {
            var (host, worker) = await UpdateService.DownloadReleaseAssetsAsync(http, applying, directory.FullName);
            requested.Should().Equal("/1.0.0/host", "/1.0.0/worker");
            File.ReadAllText(host).Should().Be("/1.0.0/host");
            File.ReadAllText(worker).Should().Be("/1.0.0/worker");
        }
        finally { directory.Delete(recursive: true); }
        service.AssetsForChannel("latest").Should().BeNull();
        service.AssetsForChannel("stable")!.WorkerUrl.Should().EndWith("/2.0.0/worker");
    }

    [Theory]
    [InlineData("missing-host")]
    [InlineData("wrong-worker-platform")]
    [InlineData("missing-worker-url")]
    [InlineData("blank-host-url")]
    public void MetadataOnlyOffersACompletePlatformPairAndRecoversAfterRefresh(string scenario)
    {
        var config = new TorrentarrConfig();
        var service = new UpdateService(NullLogger<UpdateService>.Instance, config);
        var platform = OperatingSystem.IsWindows() ? System.Runtime.InteropServices.OSPlatform.Windows
            : OperatingSystem.IsMacOS() ? System.Runtime.InteropServices.OSPlatform.OSX : System.Runtime.InteropServices.OSPlatform.Linux;
        var pattern = UpdateService.GetAssetPattern(platform, System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture);
        var workerPattern = pattern.Replace("macos-", "osx-");
        var wrongWorkerPattern = workerPattern.EndsWith("-arm64")
            ? workerPattern.Replace("-arm64", "-x64") : workerPattern.Replace("-x64", "-arm64");

        config.Settings.AutoUpdateChannel = "latest";
        service.ApplyReleaseMetadata(Release("1.0.0"), "0.0.0", pattern, "latest", allowBinary: true);
        service.AssetsForChannel("latest").Should().NotBeNull();

        config.Settings.AutoUpdateChannel = "stable";
        service.ApplyReleaseMetadata(Release("2.0.0", scenario), "0.0.0", pattern, "stable", allowBinary: true);
        var incomplete = System.Text.Json.JsonSerializer.SerializeToElement(service.BuildMetaResponse());
        incomplete.GetProperty("latest_version").GetString().Should().Be("2.0.0");
        incomplete.GetProperty("update_available").GetBoolean().Should().BeTrue();
        incomplete.GetProperty("binary_download_url").GetString().Should().BeNull();
        incomplete.GetProperty("worker_download_url").GetString().Should().BeNull();
        incomplete.GetProperty("binary_download_error").GetString().Should().Contain(pattern);
        service.AssetsForChannel("latest").Should().BeNull();
        service.AssetsForChannel("stable").Should().BeNull();

        service.ApplyReleaseMetadata(Release("2.0.0"), "0.0.0", pattern, "stable", allowBinary: true);
        var recovered = System.Text.Json.JsonSerializer.SerializeToElement(service.BuildMetaResponse());
        recovered.GetProperty("binary_download_url").GetString().Should().Be("https://example.test/2.0.0/host");
        recovered.GetProperty("worker_download_url").GetString().Should().Be("https://example.test/2.0.0/worker");
        recovered.GetProperty("binary_download_error").GetString().Should().BeNull();

        Newtonsoft.Json.Linq.JObject Release(string version, string? failure = null)
        {
            var assets = new Newtonsoft.Json.Linq.JArray();
            if (failure != "missing-host")
                assets.Add(new Newtonsoft.Json.Linq.JObject
                {
                    ["name"] = "torrentarr-" + pattern,
                    ["browser_download_url"] = failure == "blank-host-url" ? " " : $"https://example.test/{version}/host"
                });
            assets.Add(new Newtonsoft.Json.Linq.JObject
            {
                ["name"] = "torrentarr-workers-" + (failure == "wrong-worker-platform" ? wrongWorkerPattern : workerPattern),
                ["browser_download_url"] = failure == "missing-worker-url" ? null : $"https://example.test/{version}/worker"
            });
            return new() { ["tag_name"] = version, ["assets"] = assets };
        }
    }

    [Fact]
    public async Task FailedWorkerDownloadDoesNotReturnAnInstallablePairAndCanRetry()
    {
        var assets = new UpdateService.ReleaseAssets("stable", "https://example.test/host", "host.zip", null,
            "https://example.test/worker", "worker");
        var workerRequests = 0;
        using var http = new HttpClient(new DownloadHandler(_ => { }, uri =>
            uri.AbsolutePath == "/worker" && ++workerRequests == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK));
        var directory = Directory.CreateTempSubdirectory("torrentarr-update-retry-");
        try
        {
            var first = directory.CreateSubdirectory("first").FullName;
            var retry = directory.CreateSubdirectory("retry").FullName;

            var failed = await FluentActions.Awaiting(() => UpdateService.DownloadReleaseAssetsAsync(http, assets, first))
                .Should().ThrowAsync<HttpRequestException>();
            failed.Which.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            File.Exists(Path.Combine(first, "worker")).Should().BeFalse();

            var (host, worker) = await UpdateService.DownloadReleaseAssetsAsync(http, assets, retry);
            workerRequests.Should().Be(2);
            (await File.ReadAllTextAsync(host)).Should().Be("/host");
            (await File.ReadAllTextAsync(worker)).Should().Be("/worker");
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("matched")]
    [InlineData("short")]
    [InlineData("wrong-digest")]
    public async Task ReleaseDownloadChecksSizeAndDigestBeforeReturningPair(string outcome)
    {
        static string Digest(string value) => "sha256:" + Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));
        var assets = new UpdateService.ReleaseAssets("stable", "https://example.test/host", "host.zip", 5,
            "https://example.test/worker", "worker", outcome == "short" ? 9 : 7,
            Digest("/host"), Digest(outcome == "wrong-digest" ? "another" : "/worker"));
        assets.CanVerify.Should().BeTrue();
        (assets with { WorkerDigest = null }).CanVerify.Should().BeFalse();
        (assets with { WorkerDigest = "sha256:not-a-valid-hash" }).CanVerify.Should().BeFalse();
        using var http = new HttpClient(new DownloadHandler(_ => { }));
        var directory = Directory.CreateTempSubdirectory("torrentarr-update-integrity-");
        try
        {
            var download = () => UpdateService.DownloadReleaseAssetsAsync(http, assets, directory.FullName);
            if (outcome != "matched")
            {
                var error = await FluentActions.Awaiting(download).Should().ThrowAsync<IOException>();
                error.Which.Message.Should().Contain(outcome == "short" ? "length" : "digest");
                return;
            }
            var (host, worker) = await download();
            (await File.ReadAllTextAsync(host)).Should().Be("/host");
            (await File.ReadAllTextAsync(worker)).Should().Be("/worker");
        }
        finally { directory.Delete(recursive: true); }
    }

    private sealed class DownloadHandler(Action<Uri> observe, Func<Uri, HttpStatusCode>? status = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            observe(uri);
            return Task.FromResult(new HttpResponseMessage(status?.Invoke(uri) ?? HttpStatusCode.OK) { Content = new StringContent(uri.AbsolutePath) });
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Metadata_UsesNormalizedChannelAndActualBinaryEligibility(bool withWebUi)
    {
        var config = new TorrentarrConfig();
        config.Settings.AutoUpdateChannel = " NIGHTLY ";
        var service = new UpdateService(NullLogger<UpdateService>.Instance, config);
        var meta = System.Text.Json.JsonSerializer.SerializeToElement(service.BuildMetaResponse(withWebUi ? config.WebUI : null));
        meta.GetProperty("update_channel").GetString().Should().Be("nightly");
        meta.GetProperty("auto_update_supported").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task PendingUpdateNeverResolvesAnApplyFailure_OnlyVerifiedSuccessDoes()
    {
        var reporter = new Moq.Mock<Torrentarr.Core.Services.IOperationalIssueReporter>();
        reporter.Setup(r => r.ReportAsync(Moq.It.IsAny<Torrentarr.Core.Services.OperationalIssueReport>(), Moq.It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        reporter.Setup(r => r.ResolveAsync(Moq.It.IsAny<Torrentarr.Core.Services.OperationalIssueReport>(), Moq.It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var service = new UpdateService(NullLogger<UpdateService>.Instance, new TorrentarrConfig(), issues: reporter.Object);
        service.ApplyState.LastResult = "pending";
        await service.ObserveApplyResultAsync();
        reporter.Verify(r => r.ResolveAsync(Moq.It.IsAny<Torrentarr.Core.Services.OperationalIssueReport>(), Moq.It.IsAny<CancellationToken>()), Moq.Times.Never);
        service.ApplyState.LastResult = "error";
        await service.ObserveApplyResultAsync();
        reporter.Verify(r => r.ReportAsync(Moq.It.Is<Torrentarr.Core.Services.OperationalIssueReport>(r => r.Code == "update.apply"), Moq.It.IsAny<CancellationToken>()), Moq.Times.Once);
        service.ApplyState.LastResult = "success";
        await service.ObserveApplyResultAsync();
        reporter.Verify(r => r.ResolveAsync(Moq.It.Is<Torrentarr.Core.Services.OperationalIssueReport>(r => r.Code == "update.apply"), Moq.It.IsAny<CancellationToken>()), Moq.Times.Once);
    }

    [Fact]
    public async Task DockerMetadata_DisablesBinaryReplacement()
    {
        var previous = Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER");
        try
        {
            Environment.SetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER", "true");
            var service = new UpdateService(NullLogger<UpdateService>.Instance, new TorrentarrConfig());
            var meta = System.Text.Json.JsonSerializer.SerializeToElement(service.BuildMetaResponse());
            meta.GetProperty("installation_type").GetString().Should().Be("docker");
            service.CanApplyBinaries.Should().BeFalse();
            meta.GetProperty("auto_update_supported").GetBoolean().Should().BeFalse();
            await service.ApplyUpdateAsync(Moq.Mock.Of<Microsoft.Extensions.Hosting.IHostApplicationLifetime>());
            service.ApplyState.LastError.Should().Contain("Docker");
        }
        finally { Environment.SetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER", previous); }
    }

    [Fact]
    public void AssetPatterns_MatchPublishedNames()
    {
        UpdateService.GetAssetPattern(System.Runtime.InteropServices.OSPlatform.Windows, System.Runtime.InteropServices.Architecture.X64).Should().Be("windows-x64");
        UpdateService.GetAssetPattern(System.Runtime.InteropServices.OSPlatform.OSX, System.Runtime.InteropServices.Architecture.Arm64).Should().Be("macos-arm64");
        UpdateService.GetAssetPattern(System.Runtime.InteropServices.OSPlatform.Linux, System.Runtime.InteropServices.Architecture.X64).Should().Be("linux-x64");
    }

    [Fact]
    public void WindowsUpdate_UsesInstalledHostNameAndWaitsForPid()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"torrentarr-windows-update-test-{Guid.NewGuid():N}");
        var extract = Path.Combine(dir, "download");
        Directory.CreateDirectory(extract);
        try
        {
            var host = Path.Combine(dir, "custom.exe");
            File.WriteAllText(host, "old host");
            File.WriteAllText(Path.Combine(extract, "torrentarr-windows-x64.exe"), "host");
            File.WriteAllText(Path.Combine(extract, "torrentarr-workers-windows-x64.exe"), "worker");
            var script = UpdateService.PrepareWindowsUpdateScript(host, dir, extract, 12345, 6789, Path.Combine(dir, "result.json"));
            File.ReadAllText(host).Should().Be("old host");
            Directory.GetFiles(dir, "custom.exe.new-*").Should().ContainSingle();
            File.Exists(Path.Combine(extract, "torrentarr-workers-windows-x64.exe")).Should().BeTrue();
            script.Should().Contain("Get-Process -Id 12345").And.Contain("$process.WaitForExit()").And.Contain("Ticks -eq 6789");
            script.Should().Contain("LastResult='error'").And.Contain("$result.LastResult = 'success'");
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("worker-replaced")]
    [InlineData("completed")]
    [InlineData("startup-won")]
    [InlineData("lock-contended")]
    [InlineData("truncated-staging")]
    public async Task WindowsUpdate_RealHelperAndStartupUseTheSameJournal(string outcome)
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = Directory.CreateTempSubdirectory("torrentarr-windows-update-");
        var extract = dir.CreateSubdirectory("download");
        var host = Path.Combine(dir.FullName, "custom host.exe");
        var worker = Path.Combine(dir.FullName, "custom worker.exe");
        var checkpoint = Path.Combine(dir.FullName, "worker-replaced");
        var result = Path.Combine(dir.FullName, "result.json");
        try
        {
            File.WriteAllText(host, "old host");
            File.WriteAllText(worker, "old worker");
            File.WriteAllText(Path.Combine(extract.FullName, "torrentarr-windows-x64.exe"), "new host");
            File.WriteAllText(Path.Combine(extract.FullName, "torrentarr-workers-windows-x64.exe"), "new worker");
            var script = UpdateService.PrepareWindowsUpdateScript(host, dir.FullName, extract.FullName, int.MaxValue, 0,
                result, configuredWorker: worker);
            // Fixtures are not executable; suppress relaunch but leave all real swaps and journal operations intact.
            script = System.Text.RegularExpressions.Regex.Replace(script, @"(?m)^[ \t]*if \(\$claimed\) \{ Start-Process [^\r\n]*", "");
            if (outcome == "startup-won")
            {
                UpdateService.RecoverUpdateOnStartup(host, worker, result);
                File.Exists(host + ".update-pending").Should().BeFalse();
                const string guard = "if (-not [IO.File]::Exists($pending) -or [IO.File]::ReadAllText($pending) -cne $journal) { return }";
                script.Should().Contain(guard);
                var signal = checkpoint.Replace("'", "''", StringComparison.Ordinal);
                script = script.Replace(guard, guard.Replace("{ return }", $"{{ [IO.File]::WriteAllText('{signal}', 'ready'); return }}", StringComparison.Ordinal), StringComparison.Ordinal);
            }
            if (outcome == "truncated-staging")
                File.WriteAllText(Directory.GetFiles(dir.FullName, "custom worker.exe.new-*").Single(), "short");
            using var busyGate = outcome == "lock-contended"
                ? new FileStream(host + ".update-lock", FileMode.Open, FileAccess.Read, FileShare.None)
                : null;
            if (busyGate != null)
            {
                const string wait = "$wait = [Diagnostics.Stopwatch]::StartNew()";
                script.Should().Contain(wait);
                var signal = checkpoint.Replace("'", "''", StringComparison.Ordinal);
                script = script.Replace(wait, $"[IO.File]::WriteAllText('{signal}', 'ready'); " + wait, StringComparison.Ordinal);
            }
            if (outcome == "worker-replaced")
            {
                const string swap = "[Torrentarr.UpdateFiles]::Install($target.Staged, $target.Destination)";
                script.Should().Contain(swap);
                var signal = checkpoint.Replace("'", "''", StringComparison.Ordinal);
                script = script.Replace(swap, swap + $"\n[IO.File]::WriteAllText('{signal}', 'ready'); Start-Sleep -Seconds 90", StringComparison.Ordinal);
            }
            var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
            using var helper = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "powershell.exe",
                ArgumentList = { "-NoProfile", "-NonInteractive", "-EncodedCommand", encoded },
                UseShellExecute = false,
                CreateNoWindow = true
            }) ?? throw new InvalidOperationException("Unable to start the fixture’s Windows update helper.");
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                if (busyGate != null)
                {
                    while (!File.Exists(checkpoint) && !helper.HasExited)
                        await Task.Delay(20, deadline.Token);
                    File.Exists(checkpoint).Should().BeTrue();
                    await Task.Delay(300, deadline.Token);
                    busyGate.Dispose();
                }
                if (outcome == "worker-replaced")
                {
                    while (!File.Exists(checkpoint) && !helper.HasExited)
                        await Task.Delay(20, deadline.Token);
                    var error = File.Exists(result) ? File.ReadAllText(result) : null;
                    File.Exists(checkpoint).Should().BeTrue("the real Worker must have been installed: {0}", error);
                    File.ReadAllText(host).Should().Be("old host");
                    File.ReadAllText(worker).Should().Be("new worker");
                    File.Exists(host + ".update-pending").Should().BeTrue();
                    FluentActions.Invoking(() => UpdateService.RecoverUpdateOnStartup(host, worker, result)).Should().Throw<IOException>();
                    helper.Kill(entireProcessTree: true);
                }
                await helper.WaitForExitAsync(deadline.Token);
                if (outcome == "startup-won")
                {
                    helper.ExitCode.Should().Be(0);
                    File.Exists(checkpoint).Should().BeTrue("the stale helper must reach its journal rejection guard");
                }
            }
            catch (OperationCanceledException ex)
            {
                throw new TimeoutException($"Windows update helper timed out ({outcome}); checkpoint={File.Exists(checkpoint)}, journal={File.Exists(host + ".update-pending")}, result={File.Exists(result)}", ex);
            }
            finally
            {
                if (!helper.HasExited) { helper.Kill(entireProcessTree: true); await helper.WaitForExitAsync(); }
            }

            if (outcome == "worker-replaced")
            {
                File.Exists(result).Should().BeFalse();
                // Forced termination can signal exit before Windows releases the helper's file handle.
                using var releaseDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (true)
                {
                    try
                    {
                        using var gate = new FileStream(host + ".update-lock", FileMode.Open, FileAccess.Read, FileShare.None);
                        break;
                    }
                    catch (IOException ex) when (ex.HResult == unchecked((int)0x80070020)) // Sharing violation
                    {
                        await Task.Delay(20, releaseDeadline.Token);
                    }
                }
            }
            if (outcome == "truncated-staging")
            {
                File.ReadAllText(host).Should().Be("old host");
                File.ReadAllText(worker).Should().Be("old worker");
                File.ReadAllText(result).Should().Contain("A staged executable no longer matches");
            }
            UpdateService.RecoverUpdateOnStartup(host, worker, result);
            UpdateService.RecoverUpdateOnStartup(host, worker, result);
            using var status = System.Text.Json.JsonDocument.Parse(File.ReadAllText(result));
            var installed = outcome is "completed" or "lock-contended";
            status.RootElement.GetProperty("LastResult").GetString()
                .Should().Be(installed ? "success" : "error", status.RootElement.ToString());
            File.ReadAllText(host).Should().Be(installed ? "new host" : "old host");
            File.ReadAllText(worker).Should().Be(installed ? "new worker" : "old worker");
            File.Exists(host + ".update-pending").Should().BeFalse();
            Directory.GetFiles(dir.FullName, "*.bak-*").Should().BeEmpty();
            Directory.GetFiles(dir.FullName, "*.new-*").Should().BeEmpty();
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void UnixStartup_RejectsHeldInstallGateBeforeJournalPublication()
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = Directory.CreateTempSubdirectory("torrentarr-update-gate-");
        try
        {
            var host = Path.Combine(dir.FullName, "torrentarr");
            var gatePath = host + ".update-lock";
            UpdateService.RecoverUpdateOnStartup(host);
            File.Exists(gatePath).Should().BeFalse("ordinary startup does not need a writable install directory");

            using (new FileStream(gatePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                File.Exists(host + ".update-pending").Should().BeFalse();
                FluentActions.Invoking(() => UpdateService.RecoverUpdateOnStartup(host)).Should().Throw<IOException>();
            }

            File.SetUnixFileMode(gatePath, UnixFileMode.UserRead);
            UpdateService.RecoverUpdateOnStartup(host);
            File.GetUnixFileMode(gatePath).Should().Be(UnixFileMode.UserRead);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task UnixUpdateChild_WaitAfterInstallingWorker()
    {
        var fixture = Environment.GetEnvironmentVariable("TORRENTARR_NATIVE_UPDATER_FIXTURE");
        if (string.IsNullOrEmpty(fixture) || OperatingSystem.IsWindows()) return;

        await UpdateService.ApplyUnixUpdateAsync(Path.Combine(fixture, "torrentarr"), fixture,
            Path.Combine(fixture, "update-download"), Path.Combine(fixture, "torrentarr-worker"), () =>
            {
                var ready = Path.Combine(fixture, "updater-ready");
                File.WriteAllText(ready + ".tmp", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
                File.Move(ready + ".tmp", ready);
                // The smoke script kills this child at the real rename boundary.
                Thread.Sleep(TimeSpan.FromSeconds(60));
                throw new TimeoutException("The updater fixture was not interrupted.");
            });
    }

    [Fact]
    public async Task UnixUpdate_ReplacesRunningWorkerByRename()
    {
        if (!OperatingSystem.IsLinux()) return;
        var dir = Path.Combine(Path.GetTempPath(), $"torrentarr-update-test-{Guid.NewGuid():N}");
        var extracted = Path.Combine(dir, "extracted");
        Directory.CreateDirectory(extracted);
        // Multicall coreutils binaries select the command by executable name.
        var worker = Path.Combine(dir, "sleep");
        File.Copy("/bin/sleep", worker);
        File.SetUnixFileMode(worker, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var process = System.Diagnostics.Process.Start(worker, "60")!;
        try
        {
            var host = Path.Combine(dir, "torrentarr");
            await File.WriteAllTextAsync(host, "old host");
            await File.WriteAllTextAsync(Path.Combine(extracted, "torrentarr-linux-x64"), "new host");
            await File.WriteAllTextAsync(Path.Combine(extracted, "torrentarr-workers-linux-x64"), "new worker");
            await UpdateService.ApplyUnixUpdateAsync(host, dir, extracted, configuredWorker: worker);
            (await File.ReadAllTextAsync(worker)).Should().Be("new worker");
            (await File.ReadAllTextAsync(host)).Should().Be("new host");
            process.HasExited.Should().BeFalse();
            File.GetUnixFileMode(worker).Should().HaveFlag(UnixFileMode.UserExecute);
        }
        finally
        {
            if (!process.HasExited) process.Kill();
            await process.WaitForExitAsync();
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData(0, false, false)]
    [InlineData(42, true, false)]
    [InlineData(42, false, true)]
    public void ConfirmReadinessRequiresInitializedCurrentWorkers(long revision, bool restart, bool ready)
    {
        var worker = new Torrentarr.Core.Interfaces.ProcessStatus
        {
            IsAlive = true,
            LastHeartbeat = DateTime.UtcNow,
            ConfigRevision = revision,
            RestartRequested = restart
        };
        UpdateService.AreWorkersReady([worker]).Should().Be(ready);
        UpdateService.AreWorkersReady([]).Should().BeTrue("a Host with no configured workers can confirm its own startup");
    }

    [Fact]
    public async Task CompleteInstallRetainsOldPairUntilMatchingStartupConfirmation()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("torrentarr-update-pending-ready-");
        try
        {
            var host = Path.Combine(root.FullName, "host");
            var worker = Path.Combine(root.FullName, "worker");
            var extracted = root.CreateSubdirectory("extracted").FullName;
            await File.WriteAllTextAsync(host, "previous host");
            await File.WriteAllTextAsync(worker, "previous worker");
            await File.WriteAllTextAsync(Path.Combine(extracted, "torrentarr-linux-x64"), "new host");
            await File.WriteAllTextAsync(Path.Combine(extracted, "torrentarr-workers-linux-x64"), "new worker");
            await UpdateService.ApplyUnixUpdateAsync(host, root.FullName, extracted, worker, requireReady: true);

            var pending = UpdateService.RecoverUpdateOnStartup(host, worker)!;
            pending.Should().NotBeNull();
            (await File.ReadAllTextAsync(host + ".bak-" + pending.Suffix)).Should().Be("previous host");
            (await File.ReadAllTextAsync(worker + ".bak-" + pending.Suffix)).Should().Be("previous worker");
            FluentActions.Invoking(() => UpdateService.EnsureNoPendingUpdate(host)).Should().Throw<IOException>();
            UpdateService.ConfirmInstalledUpdate(pending with { Suffix = Guid.NewGuid().ToString("N") }).Should().BeFalse();
            var another = () => UpdateService.ApplyUnixUpdateAsync(host, root.FullName, extracted, worker, requireReady: true);
            await FluentActions.Awaiting(another).Should().ThrowAsync<IOException>();

            UpdateService.ConfirmInstalledUpdate(pending).Should().BeTrue();
            FluentActions.Invoking(() => UpdateService.EnsureNoPendingUpdate(host)).Should().NotThrow();
            File.Exists(host + ".bak-" + pending.Suffix).Should().BeFalse();
            File.Exists(worker + ".bak-" + pending.Suffix).Should().BeFalse();
            File.Exists(host + ".update-pending").Should().BeFalse();
            (await File.ReadAllTextAsync(host)).Should().Be("new host");
            (await File.ReadAllTextAsync(worker)).Should().Be("new worker");
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task UnixUpdate_UsesCustomWorkerPath_AndRestoresItIfHostReplacementFails()
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = Path.Combine(Path.GetTempPath(), $"torrentarr-update-pair-{Guid.NewGuid():N}");
        var extracted = Path.Combine(dir, "download");
        Directory.CreateDirectory(extracted);
        var worker = Path.Combine(dir, "custom worker");
        var host = Path.Combine(dir, "host");
        try
        {
            File.WriteAllText(worker, "old worker");
            File.WriteAllText(host, "old host");
            File.WriteAllText(Path.Combine(extracted, "torrentarr-linux-x64"), "new host");
            File.WriteAllText(Path.Combine(extracted, "torrentarr-workers-linux-x64"), "new worker");
            await FluentActions.Awaiting(() => UpdateService.ApplyUnixUpdateAsync(host, dir, extracted, worker, () =>
            {
                File.ReadAllText(worker).Should().Be("new worker");
                File.ReadAllText(host).Should().Be("old host");
                File.Exists(host + ".update-pending").Should().BeTrue();
                throw new IOException("Fixture interruption after Worker replacement");
            })).Should().ThrowAsync<IOException>().WithMessage("Fixture interruption after Worker replacement");
            File.ReadAllText(worker).Should().Be("old worker");
            Directory.GetFiles(dir, "*.bak-*").Should().BeEmpty();
            File.ReadAllText(host).Should().Be("old host");
            File.Exists(host + ".update-pending").Should().BeFalse();
            await UpdateService.ApplyUnixUpdateAsync(host, dir, extracted, worker);
            File.ReadAllText(worker).Should().Be("new worker");
            File.ReadAllText(host).Should().Be("new host");
            File.Exists(Path.Combine(dir, "torrentarr-workers-linux-x64")).Should().BeFalse();
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("staged", "old host", "old worker", true)]
    [InlineData("worker-replaced", "old host", "new worker", true)]
    [InlineData("both-replaced", "new host", "new worker", true)]
    [InlineData("externally-changed", "new host", "unknown worker", false)]
    [InlineData("missing-backup", "old host", "new worker", false)]
    [InlineData("different-configured-path", "old host", "new worker", false)]
    public void UpdateRecovery_OnlyUsesVerifiedFiles(string cut, string hostBytes, string workerBytes, bool canRecover)
    {
        var dir = Directory.CreateTempSubdirectory("torrentarr-update-recovery-");
        try
        {
            var host = Path.Combine(dir.FullName, "host");
            var worker = Path.Combine(dir.FullName, "worker");
            var pathAtStartup = cut == "different-configured-path" ? worker + "-changed" : worker;
            var suffix = Guid.NewGuid().ToString("N");
            var pending = host + ".update-pending";
            static string Digest(string text) => Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));

            File.WriteAllText(host, hostBytes);
            File.WriteAllText(worker, workerBytes);
            File.WriteAllText(host + ".bak-" + suffix, "old host");
            if (cut != "missing-backup") File.WriteAllText(worker + ".bak-" + suffix, "old worker");
            File.WriteAllText(pending, System.Text.Json.JsonSerializer.Serialize(new
            {
                Suffix = suffix,
                WorkerPath = worker,
                OldHost = Digest("old host"),
                NewHost = Digest("new host"),
                OldWorker = Digest("old worker"),
                NewWorker = Digest("new worker")
            }));

            if (canRecover)
            {
                UpdateService.RecoverUpdate(host, pathAtStartup);
                UpdateService.RecoverUpdate(host, pathAtStartup);
                File.Exists(pending).Should().BeFalse();
                File.ReadAllText(worker).Should().Be(hostBytes == "old host" ? "old worker" : "new worker");
            }
            else
            {
                FluentActions.Invoking(() => UpdateService.RecoverUpdate(host, pathAtStartup)).Should().Throw<IOException>();
                File.Exists(pending).Should().BeTrue();
                File.Exists(host + ".bak-" + suffix).Should().BeTrue();
                File.ReadAllText(worker).Should().Be(workerBytes);
            }
            File.ReadAllText(host).Should().Be(hostBytes);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VerifiedPairStartsAndRetainsJournalUntilFinalizationSucceeds(bool resultBlocked)
    {
        var dir = Directory.CreateTempSubdirectory("torrentarr-update-finalize-");
        try
        {
            var extract = dir.CreateSubdirectory("download");
            var host = Path.Combine(dir.FullName, "fixture.exe");
            var worker = Path.Combine(dir.FullName, "worker.exe");
            var result = Path.Combine(dir.FullName, "result.json");
            var pending = host + ".update-pending";
            File.WriteAllText(host, "old host");
            File.WriteAllText(worker, "old worker");
            File.WriteAllText(Path.Combine(extract.FullName, "torrentarr-windows-x64.exe"), "new host");
            File.WriteAllText(Path.Combine(extract.FullName, "torrentarr-workers-windows-x64.exe"), "new worker");
            void Prepare() => UpdateService.PrepareWindowsUpdateScript(host, dir.FullName, extract.FullName,
                int.MaxValue, 0, result, configuredWorker: worker);
            Prepare();
            var stagedHost = Directory.GetFiles(dir.FullName, "fixture.exe.new-*").Single();
            var stagedWorker = Directory.GetFiles(dir.FullName, "worker.exe.new-*").Single();
            File.Move(stagedWorker, worker, overwrite: true);
            var barrier = resultBlocked ? result : stagedHost;
            if (!resultBlocked) File.Delete(stagedHost);
            Directory.CreateDirectory(barrier);
            var helperResult = """{"LastResult":"error","LastError":"helper detail","CompletedAt":"2026-01-01T00:00:00Z"}""";
            if (!resultBlocked) File.WriteAllText(result, helperResult);

            UpdateService.RecoverUpdate(host, worker, result).Should().BeFalse();
            File.ReadAllText(host).Should().Be("old host");
            File.ReadAllText(worker).Should().Be("old worker");
            File.Exists(pending).Should().BeTrue();
            FluentActions.Invoking(Prepare).Should().Throw<IOException>().WithMessage("*cleanup*");
            File.Exists(pending).Should().BeTrue();

            Directory.Delete(barrier);
            UpdateService.RecoverUpdate(host, worker, result).Should().BeFalse();
            File.Exists(pending).Should().BeFalse();
            Directory.GetFiles(dir.FullName, "*.bak-*").Should().BeEmpty();
            Directory.GetFiles(dir.FullName, "*.new-*").Should().BeEmpty();
            if (resultBlocked) File.ReadAllText(result).Should().Contain("The update was interrupted");
            else File.ReadAllText(result).Should().Be(helperResult);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("worker.dll")]
    [InlineData("missing-worker")]
    [InlineData("host")]
    public async Task Update_RejectsUnsupportedOverridesBeforeChangingHost(string overrideName)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"torrentarr-update-invalid-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var host = Path.Combine(dir, "host");
            File.WriteAllText(host, "old host");
            File.WriteAllText(Path.Combine(dir, "worker.dll"), "dll");
            File.WriteAllText(Path.Combine(dir, "torrentarr-linux-x64"), "new host");
            File.WriteAllText(Path.Combine(dir, "torrentarr-workers-linux-x64"), "new worker");
            await FluentActions.Awaiting(() => UpdateService.ApplyUnixUpdateAsync(host, dir, dir, Path.Combine(dir, overrideName))).Should().ThrowAsync<InvalidOperationException>();
            File.ReadAllText(host).Should().Be("old host");
            Directory.GetFiles(dir, "*.new-*").Should().BeEmpty();
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("latest", "latest")]
    [InlineData("stable", "stable")]
    [InlineData("nightly", "nightly")]
    [InlineData("beta", "latest")]
    public void AutoUpdateChannel_NormalizesConfiguredValue(string raw, string expected)
    {
        var config = new TorrentarrConfig();
        config.Settings.AutoUpdateChannel = raw;
        var svc = new UpdateService(NullLogger<UpdateService>.Instance, config);

        svc.AutoUpdateChannel.Should().Be(expected);
    }

    [Fact]
    public async Task ApplyUpdateAsync_SourceBuild_SetsErrorWithoutApplying()
    {
        var prev = Environment.GetEnvironmentVariable("TORRENTARR_SOURCE_BUILD");
        try
        {
            Environment.SetEnvironmentVariable("TORRENTARR_SOURCE_BUILD", "true");
            var config = new TorrentarrConfig();
            var svc = new UpdateService(NullLogger<UpdateService>.Instance, config);

            UpdateService.IsSourceBuild().Should().BeTrue();
            await svc.ApplyUpdateAsync(lifetime: null!, CancellationToken.None);

            svc.ApplyState.LastResult.Should().Be("error");
            svc.ApplyState.LastError.Should().Contain("source");
            svc.CanApplyBinaries.Should().BeFalse();
        }
        finally
        {
            Environment.SetEnvironmentVariable("TORRENTARR_SOURCE_BUILD", prev);
        }
    }

    [Fact]
    public async Task ApplyUpdateAsync_NightlyChannel_RefusesWhenNotSourceBuildEnv()
    {
        // This workspace typically has a .git directory, so source-build detection wins first.
        // Assert the nightly message when TORRENTARR_SOURCE_BUILD is unset only if IsSourceBuild is false.
        var config = new TorrentarrConfig();
        config.Settings.AutoUpdateChannel = "nightly";
        var svc = new UpdateService(NullLogger<UpdateService>.Instance, config);
        svc.AutoUpdateChannel.Should().Be("nightly");

        if (UpdateService.IsSourceBuild())
        {
            svc.CanApplyBinaries.Should().BeFalse();
            return;
        }

        await svc.ApplyUpdateAsync(lifetime: null!, CancellationToken.None);
        svc.ApplyState.LastResult.Should().Be("error");
        svc.ApplyState.LastError.Should().Contain("Nightly");
    }

    [Theory]
    [InlineData("v6.14.3-2", true)]
    [InlineData("6.14.3-9", true)]
    [InlineData("6.14.3-1", false)]
    [InlineData("6.14.3", false)]
    [InlineData("v6.14.3", false)]
    [InlineData("6.14.3-rc.1", false)]
    [InlineData("", false)]
    public void IsWeeklyBuildTag_DetectsNumericBuildSuffix(string tag, bool expected)
    {
        UpdateService.IsWeeklyBuildTag(tag).Should().Be(expected);
    }

    [Theory]
    [InlineData("latest", false, "6.14.3-2", false)]
    [InlineData("stable", false, "6.14.3-2", true)]
    [InlineData("stable", false, "6.14.3-1", false)]
    [InlineData("stable", false, "v6.14.3", false)]
    [InlineData("stable", true, "v6.14.3-1", true)]
    [InlineData("nightly", true, "6.14.3-2", false)]
    public void SkipReleaseForChannel_StableSkipsPrereleaseAndWeeklyBuilds(
        string channel, bool prerelease, string tag, bool skip)
    {
        UpdateService.SkipReleaseForChannel(channel, prerelease, tag).Should().Be(skip);
    }

    [Theory]
    [InlineData("6.14.3-2", "6.14.3-1", true)]
    [InlineData("6.14.3-1", "6.14.3", true)]
    [InlineData("6.14.4-1", "6.14.3-9", true)]
    [InlineData("6.14.3-1", "6.14.3-1", false)]
    [InlineData("6.14.3-1", "6.14.3-2", false)]
    [InlineData("v6.14.3-1", "6.14.3-1", false)]
    [InlineData("6.20.0-1", "6.20.0-1-pr.563.1774.1", false)]
    [InlineData("6.20.0-2", "6.20.0-1-pr.563.1774.1", true)]
    [InlineData("6.20.1-1", "6.20.0-1-pr.563.1774.2", true)]
    [InlineData("6.20.1-1", "6.20.0-1+af26a1fb71b9", true)]
    public void IsNewerVersion_UnderstandsBuildChannelTags(string latest, string current, bool expected)
    {
        UpdateService.IsNewerVersion(latest, current).Should().Be(expected);
    }

    [Theory]
    [InlineData("6.20.0-1", "6.20.1-1", false)]
    [InlineData("6.20.0-1+af26a1fb71b9", "6.20.1-1", false)]
    [InlineData("6.20.0-1", "v6.20.0-1", false)]
    [InlineData("6.20.0-1+af26a1fb71b9", "v6.20.0-1", true)]
    [InlineData("6.20.0-1-pr.563.1774.2", "v6.20.0-1", true)]
    [InlineData("6.20.0-2", "6.20.0-1", true)]
    [InlineData("6.20.0-1+af26a1fb71b9", null, false)]
    public void IsTestBuild_ComparesAgainstLatestPublishedRelease(string current, string? latest, bool expected)
    {
        UpdateService.IsTestBuild(current, latest).Should().Be(expected);
    }

    [Fact]
    public async Task LatestPublishedLookupFailureDoesNotPreventStableUpdateCheck()
    {
        var config = new TorrentarrConfig();
        config.Settings.AutoUpdateChannel = "stable";
        var service = new UpdateService(NullLogger<UpdateService>.Instance, config)
        {
            ReleaseFetcher = (_, channel, _) => channel == "latest"
                ? throw new HttpRequestException("Latest release unavailable")
                : Task.FromResult<Newtonsoft.Json.Linq.JObject?>(new() { ["tag_name"] = "v100.0.0" })
        };

        await service.CheckForUpdateAsync();

        var meta = Newtonsoft.Json.Linq.JObject.FromObject(service.BuildMetaResponse());
        meta.Value<string>("latest_version").Should().Be("100.0.0");
        meta.Value<bool>("update_available").Should().BeTrue();
        meta.Value<bool>("is_test_build").Should().BeFalse();
    }
}
