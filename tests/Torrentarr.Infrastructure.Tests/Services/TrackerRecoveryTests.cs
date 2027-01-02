using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class TrackerRecoveryTests : IDisposable
{
    private readonly TorrentarrDbContext _db = new(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
    private readonly Mock<ITorrentClient> _client = new();
    private readonly Mock<ITorrentClientRegistry> _registry = new();
    private readonly TorrentarrConfig _config = new();
    private readonly TorrentClientInstanceConfig _settings = new();
    private readonly TorrentInfo _torrent = new()
    {
        ClientInstanceId = "client",
        Hash = "hash",
        AddedOn = 1,
        State = "stalledUP",
        Progress = 1,
        Category = "outside-arr",
        RatioLimit = -1,
        SeedingTimeLimit = -1,
        InactiveSeedingTimeLimit = -1
    };
    private readonly List<TorrentTracker> _trackers = [new() { Url = "https://tracker.example/announce", Status = 4, Msg = "Connection timed out" }];
    private readonly List<ProtectionDecision> _decisions = [new() { State = "unknown", UnknownReason = "tracker-accounting-unconfirmed" }];

    public TrackerRecoveryTests()
    {
        _db.Database.OpenConnection(); _db.Database.EnsureCreated();
        _config.TorrentClients["client"] = _settings;
        _registry.Setup(r => r.GetClient("client")).Returns(_client.Object);
        _client.Setup(c => c.GetTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string hash, CancellationToken _) => hash == _torrent.Hash ? _torrent : null);
        _client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        _client.Setup(c => c.ReannounceTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _client.Setup(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync([_torrent]);
        _client.Setup(c => c.GetTorrentTrackersAsync(It.Is<string>(hash => hash == _torrent.Hash), It.IsAny<CancellationToken>())).ReturnsAsync(_trackers);
        _client.Setup(c => c.ResumeTorrentsAsync(It.Is<List<string>>(hashes => hashes.Count == 1 && hashes[0] == "hash"), It.IsAny<CancellationToken>())).ReturnsAsync(true);
    }
    private Task<bool> Recover(DateTimeOffset now, bool budget = true, CancellationToken ct = default) =>
        TrackerRecovery.RecoverAsync(_db, _config, _settings, _client.Object, _torrent, _trackers, _decisions, now, budget, ct, _registry.Object);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReannounceDoesNotApplyToReplacementOrNewlyIgnoredTorrent(bool ignored)
    {
        var fresh = Newtonsoft.Json.Linq.JObject.FromObject(_torrent).ToObject<TorrentInfo>()!;
        fresh.ClientInstanceId = _torrent.ClientInstanceId;
        if (ignored) fresh.Tags = TorrentTags.Ignored;
        else fresh.AddedOn++;
        _client.Setup(c => c.GetTorrentAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(fresh);

        (await Recover(DateTimeOffset.UtcNow)).Should().BeFalse();

        _client.Verify(c => c.ReannounceTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
        MaintenancePersistence.Read<TrackerRetryState>(_db, MaintenancePersistence.Key("client", _torrent.Hash, "tracker-retry")).Attempts.Should().Be(0);
    }

    [Theory]
    [InlineData("added-host")]
    [InlineData("changed-rejection")]
    [InlineData("changed-cooldown")]
    [InlineData("changed-tier")]
    public async Task ReannounceDefersWhenFreshTrackerEvidenceDiffers(string change)
    {
        var now = DateTimeOffset.UtcNow;
        var fresh = new List<TorrentTracker> { new() { Url = _trackers[0].Url, Status = _trackers[0].Status, Msg = _trackers[0].Msg } };
        if (change == "added-host") fresh.Add(new() { Url = "https://other.example/announce", Status = 2 });
        if (change == "changed-rejection") fresh[0].Msg = "Invalid passkey";
        if (change == "changed-cooldown") fresh[0].NextAnnounce = now.AddMinutes(30).ToUnixTimeSeconds();
        if (change == "changed-tier") fresh[0].Tier = 1;
        _client.Setup(c => c.GetTorrentTrackersAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(fresh);

        (await Recover(now)).Should().BeFalse();
        _decisions[0].RecoveryStatus.Should().Contain("tracker evidence changed");
        _client.Verify(c => c.ReannounceTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
        MaintenancePersistence.Read<TrackerRetryState>(_db, MaintenancePersistence.Key("client", _torrent.Hash, "tracker-retry")).Attempts.Should().Be(0);
    }

    [Fact]
    public async Task ReannounceDefersWhenFreshTrackerReadFails()
    {
        _client.Setup(c => c.GetTorrentTrackersAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("Fixture temporarily unavailable"));
        (await Recover(DateTimeOffset.UtcNow)).Should().BeFalse();
        _decisions[0].RecoveryStatus.Should().Contain("could not be verified");
        _client.Verify(c => c.ReannounceTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
        MaintenancePersistence.Read<TrackerRetryState>(_db, MaintenancePersistence.Key("client", _torrent.Hash, "tracker-retry")).Attempts.Should().Be(0);
    }

    [Fact]
    public async Task RetriesUseDurableExponentialCooldown_AndNeverClearProtection()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var minutes in new[] { 0, 10, 30, 70, 130 })
        {
            (await Recover(now.AddMinutes(minutes))).Should().BeTrue();
            (await Recover(now.AddMinutes(minutes + 1))).Should().BeFalse();
        }
        _decisions[0].State.Should().Be("unknown");
        _decisions[0].NextTrackerRetry.Should().Be(now.AddMinutes(190));
        _client.Verify(c => c.ReannounceTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Exactly(5));
        _trackers[0].Status = 2; _trackers[0].Msg = "";
        await Recover(now.AddMinutes(131));
        MaintenancePersistence.Read<TrackerRetryState>(_db, MaintenancePersistence.Key("client", _torrent.Hash, "tracker-retry")).Attempts.Should().Be(0);
        _trackers[0].Status = 4;
        (await Recover(now.AddMinutes(132))).Should().BeFalse();
        (await Recover(now.AddMinutes(140))).Should().BeTrue();
    }

    [Theory]
    [InlineData("torrent has been deleted")]
    [InlineData("torrent does not exist")]
    [InlineData("InfoHash not found.")]
    [InlineData("unregistered torrent")]
    [InlineData("Invalid passkey")]
    [InlineData("You already have 3 peers on this torrent")]
    [InlineData("Unauthorized")]
    public async Task DefinitiveRejectionsAreNotRetried(string message)
    {
        _trackers[0].Msg = message;
        (await Recover(DateTimeOffset.UtcNow)).Should().BeFalse();
        _client.Verify(c => c.ReannounceTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Theory]
    [InlineData(4, "Torrent has been deleted.", true)]
    [InlineData(5, "unregistered torrent", true)]
    [InlineData(5, "This torrent does not exist.", true)]
    [InlineData(5, "Torrent not registered with this tracker", true)]
    [InlineData(2, "This torrent does not exist.", false)]
    [InlineData(5, "Torrent not registered with this tracker: invalid passkey", false)]
    [InlineData(6, "InfoHash not found.", true)]
    [InlineData(2, "Torrent has been deleted.", false)]
    [InlineData(4, "Torrent has not been deleted.", false)]
    [InlineData(4, "unregistered torrent passkey is invalid", false)]
    [InlineData(4, "account banned", false)]
    [InlineData(4, "Timed out", false)]
    public void RegistrationLossRequiresDefinitiveTorrentSpecificFailure(int status, string message, bool expected)
    {
        TrackerRecovery.TorrentRegistrationLost(status, message).Should().Be(expected);
    }

    [Fact]
    public void OnlyFullyRejectedRealTrackerHostsAreExempt()
    {
        TorrentTracker lost = new() { Url = "https://first.example/announce", Tier = 0, Status = 4, Msg = "Torrent has been deleted." };
        TorrentTracker sibling = new() { Url = "https://first.example/backup", Tier = 1, Status = 1 };
        TorrentTracker other = new() { Url = "https://second.example/announce", Tier = 2, Status = 2 };
        TorrentTracker pseudo = new() { Url = "DHT", Tier = -1, Status = 0 };
        TrackerRecovery.AllRegistrationsLost([pseudo]).Should().BeFalse();
        TrackerRecovery.AllRegistrationsLost([lost, pseudo]).Should().BeTrue();
        TrackerRecovery.AllRegistrationsLost([lost, sibling]).Should().BeFalse();
        TrackerRecovery.WithoutLostRegistrations([lost, sibling, other]).Should().HaveCount(3);
        TrackerRecovery.WithoutLostRegistrations([lost, other, pseudo]).Should().Equal(other, pseudo);
    }

    [Theory]
    [InlineData("InfoHash not found.")]
    [InlineData("Info hash not found")]
    public void MissingInfoHashUsesTheConfiguredTorrentNotFoundPolicy(string message)
    {
        var tracker = _trackers[0];
        tracker.Msg = message;
        TrackerRecovery.Diagnose(message).Cause.Should().Be("registration");
        MaintenanceRecovery.MatchesUnregistered(tracker, new()).Should().BeTrue();
        MaintenanceRecovery.MatchesUnregistered(tracker, new() { Messages = ["torrent has been deleted"] }).Should().BeFalse();
        tracker.Status = 2;
        MaintenanceRecovery.MatchesUnregistered(tracker, new()).Should().BeFalse();
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public async Task AllSupportedFailureStatusesAreRecoverable(int status)
    {
        _trackers[0].Status = status;
        _trackers[0].Msg = "";
        (await Recover(DateTimeOffset.UtcNow)).Should().BeTrue();
    }

    [Fact]
    public async Task RateLimitHonorsAdvertisedTimeAndSharesCooldownAcrossTorrents()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        _trackers[0].Status = 2;
        _trackers[0].Msg = "Rate limit exceeded. Please wait.; ";
        _trackers[0].NextAnnounce = now.AddMinutes(30).ToUnixTimeSeconds();
        _trackers[0].MinAnnounce = now.AddMinutes(5).ToUnixTimeSeconds();
        (await Recover(now)).Should().BeFalse();
        _decisions[0].NextTrackerRetry.Should().Be(now.AddMinutes(30));
        (await Recover(now.AddMinutes(29))).Should().BeFalse();
        (await Recover(now.AddMinutes(30))).Should().BeTrue();
        _torrent.Hash = "another-torrent";
        _trackers[0].Status = 6; _trackers[0].Msg = "Connection timed out";
        _trackers[0].NextAnnounce = null; _trackers[0].MinAnnounce = null;
        (await Recover(now.AddMinutes(31))).Should().BeFalse("the tracker-wide cooldown survives a different torrent and a new helper call");
        _decisions[0].NextTrackerRetry.Should().Be(now.AddMinutes(40));
        _torrent.ClientInstanceId = "another-client";
        _config.TorrentClients["another-client"] = _settings;
        _registry.Setup(r => r.GetClient("another-client")).Returns(_client.Object);
        (await Recover(now.AddMinutes(31))).Should().BeTrue("clients retain independent announce cooldowns");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransientRetryCooldownIsSharedAcrossTorrents(bool equivalentHost)
    {
        var now = DateTimeOffset.UtcNow;
        (await Recover(now)).Should().BeTrue();
        _torrent.Hash = "another-torrent";
        if (equivalentHost)
        {
            _config.Trackers = [new() { ClientIds = ["client"], Uri = "tracker.example", Aliases = ["alternate.example"] }];
            _trackers[0].Url = "https://alternate.example/announce";
        }
        (await Recover(now.AddMinutes(1))).Should().BeFalse();
        (await Recover(now.AddMinutes(10))).Should().BeTrue();
        _client.Verify(c => c.ReannounceTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task RateLimitWindowAdvancesOnlyForExplicitLaterAnnounce()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var tracker = _trackers[0];
        tracker.Status = 5;
        tracker.Msg = "You last announced 64 s ago. Please respect the min interval.";
        tracker.NextAnnounce = now.AddMinutes(30).ToUnixTimeSeconds();
        var decision = _decisions[0];
        decision.Tracker = "tracker.example";
        decision.TrackerStatus = tracker.Status;
        decision.TrackerMessage = tracker.Msg;
        (await Recover(now)).Should().BeFalse();
        decision.ExpectedTrackerAnnounce.Should().Be(now.AddMinutes(30));
        var expires = decision.AnnounceCooldownUntil!.Value;
        tracker.NextAnnounce = now.AddHours(1).ToUnixTimeSeconds();
        decision.AnnounceCooldownUntil = null;
        decision.ExpectedTrackerAnnounce = null;
        (await Recover(expires.AddSeconds(1))).Should().BeFalse();
        decision.ExpectedTrackerAnnounce.Should().Be(now.AddHours(1));
        var extended = decision.AnnounceCooldownUntil!.Value;
        decision.AnnounceCooldownUntil = null;
        decision.ExpectedTrackerAnnounce = null;
        (await Recover(extended.AddSeconds(1), budget: false)).Should().BeFalse();
        decision.AnnounceCooldownUntil.Should().BeNull("an unchanged, expired explicit announce cannot keep extending the visibility window");
        _client.Verify(c => c.ReannounceTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task EquivalentRateLimitUsesLongestCooldownAndExposesDeadlineRisk(bool reverse, bool persistedShared)
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        const string message = "Please respect the min interval.";
        _config.Trackers = [new() { ClientIds = ["client"], Uri = "tracker.example", Aliases = ["alternate.example"] }];
        var primary = _trackers[0];
        primary.Status = 5;
        primary.Msg = message;
        primary.NextAnnounce = now.AddMinutes(persistedShared ? 10 : 60).ToUnixTimeSeconds();
        _trackers.Add(new() { Url = "https://alternate.example/announce", Status = 5, Msg = message, NextAnnounce = now.AddMinutes(10).ToUnixTimeSeconds() });
        if (reverse) _trackers.Reverse();
        if (persistedShared)
            MaintenancePersistence.Write(_db, MaintenancePersistence.Key("client", "tracker.example", "tracker-announce-cooldown"), new TrackerRetryState { NextAttempt = now.AddHours(1) });
        var decision = _decisions[0];
        decision.Tracker = "tracker.example";
        decision.TrackerStatus = 5;
        decision.TrackerMessage = message;
        decision.DeadlineRisk = "critical";
        decision.LatestRecoveryStart = now.AddMinutes(30);
        (await Recover(now)).Should().BeFalse();
        decision.ExpectedTrackerAnnounce.Should().Be(now.AddHours(1));
        decision.AnnounceCooldownUntil.Should().Be(now.AddHours(1).AddSeconds(_settings.TorrentScanIntervalSeconds));
        OperationalIssueMonitor.ProtectionIssues([decision]).Should().ContainSingle();
    }

    [Theory]
    [InlineData("[2001:0db8::1]", "[2001:db8::1]", true)]
    [InlineData("bücher.example", "xn--bcher-kva.example", true)]
    [InlineData("tracker.example", "sub.tracker.example", false)]
    public async Task ConfiguredDecisionUsesNormalizedScopedHostForCooldownAndDeadline(string configuredHost, string announceHost, bool alias)
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        const string message = "Please respect the min interval.";
        _torrent.AddedOn = now.ToUnixTimeSeconds();
        _torrent.IsPrivate = true;
        _config.Trackers = [new()
        {
            ClientIds = ["client"],
            Uri = $"https://{configuredHost}/announce",
            Aliases = alias ? ["alternate.example"] : [],
            Protection = new() { MinimumSeedHours = 1, AdditionalSeedHours = 0, AccountingGraceMinutes = 0, RecoveryReserveHours = 0, FulfillmentHours = 1.5 }
        }];
        var primary = _trackers[0];
        primary.Url = $"https://{announceHost}/announce";
        primary.Status = 5;
        primary.Msg = message;
        primary.NextAnnounce = now.AddMinutes(alias ? 10 : 60).ToUnixTimeSeconds();
        if (alias)
            _trackers.Add(new() { Url = "https://alternate.example/announce", Status = 5, Msg = message, NextAnnounce = now.AddHours(1).ToUnixTimeSeconds() });

        var service = new SeedingService(Microsoft.Extensions.Logging.Abstractions.NullLogger<SeedingService>.Instance, _db, _config, _registry.Object);
        var decision = service.GetProtectionDecisions(_torrent, _trackers).Should().ContainSingle().Subject;
        decision.LatestRecoveryStart.Should().Be(now.AddMinutes(30));
        _decisions.Clear();
        _decisions.Add(decision);

        (await Recover(now)).Should().BeFalse();
        decision.ExpectedTrackerAnnounce.Should().Be(now.AddHours(1));
        decision.AnnounceCooldownUntil.Should().Be(now.AddHours(1).AddSeconds(_settings.TorrentScanIntervalSeconds));
        OperationalIssueMonitor.ProtectionIssues([decision]).Should().ContainSingle();
        _client.Verify(c => c.ReannounceTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Theory]
    [InlineData(2, "")]
    [InlineData(4, "Connection timed out")]
    [InlineData(5, "Please respect the min interval.")]
    public async Task MaximumNativeAnnounceCannotOverflowTrackerInspection(int status, string message)
    {
        var now = DateTimeOffset.UtcNow;
        var tracker = _trackers[0];
        tracker.Status = status;
        tracker.Msg = message;
        tracker.MinAnnounce = 253402300799;
        var decision = _decisions[0];
        decision.Tracker = "tracker.example";
        decision.TrackerStatus = status;
        decision.TrackerMessage = message;
        (await Recover(now)).Should().BeFalse();
        _client.Verify(c => c.ReannounceTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
        if (status == 5)
        {
            decision.ExpectedTrackerAnnounce.Should().Be(DateTimeOffset.FromUnixTimeSeconds(253402300799));
            decision.AnnounceCooldownUntil.Should().Be(DateTimeOffset.MaxValue);
        }
        else if (status == 4) decision.NextTrackerRetry.Should().Be(DateTimeOffset.FromUnixTimeSeconds(253402300799));
    }

    [Fact]
    public async Task NearMaximumSharedCooldownAndMinimumPersistedWindowCannotOverflow()
    {
        var now = DateTimeOffset.UtcNow;
        var nearMax = DateTimeOffset.MaxValue.AddSeconds(-1);
        _trackers[0].Status = 5;
        _trackers[0].Msg = "Please respect the min interval.";
        _decisions[0].Tracker = "tracker.example";
        _decisions[0].TrackerMessage = _trackers[0].Msg;
        _decisions[0].TrackerStatus = 5;
        MaintenancePersistence.Write(_db, MaintenancePersistence.Key("client", "tracker.example", "tracker-announce-cooldown"), new TrackerRetryState { NextAttempt = nearMax });
        MaintenancePersistence.Write(_db, MaintenancePersistence.Key("client", _torrent.Hash, "tracker-cooldown-window:tracker.example"), new TrackerRetryState { AddedOn = _torrent.AddedOn, NextAttempt = DateTimeOffset.MinValue });
        (await Recover(now)).Should().BeFalse();
        _decisions[0].ExpectedTrackerAnnounce.Should().Be(nearMax);
        _decisions[0].AnnounceCooldownUntil.Should().Be(DateTimeOffset.MaxValue);
        _client.Verify(c => c.ReannounceTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task FailureRespectsClientMinimumAndNextAnnounceTimes()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        _trackers[0].Status = 6;
        _trackers[0].NextAnnounce = now.AddMinutes(5).ToUnixTimeSeconds();
        _trackers[0].MinAnnounce = now.AddMinutes(7).ToUnixTimeSeconds();
        (await Recover(now)).Should().BeFalse();
        _decisions[0].NextTrackerRetry.Should().Be(now.AddMinutes(7));
        (await Recover(now.AddMinutes(7))).Should().BeTrue();
    }

    [Fact]
    public async Task BudgetUnsupportedClientsAndExclusionsPreventRequests()
    {
        var now = DateTimeOffset.UtcNow;
        (await Recover(now, false)).Should().BeFalse();
        _client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.None);
        (await Recover(now)).Should().BeFalse();
        _decisions[0].RecoveryStatus.Should().Contain("does not support");
        _client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        _settings.TrackerRecoveryEnabled = false;
        (await Recover(now)).Should().BeFalse();
        _settings.TrackerRecoveryEnabled = true;
        _torrent.Tags = "qBitrr-ignored";
        (await Recover(now)).Should().BeFalse();
        _torrent.Tags = ""; _settings.Maintenance.ExcludedCategories.Add("outside-arr");
        (await Recover(now)).Should().BeFalse();
        _client.Verify(c => c.ReannounceTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Theory]
    [InlineData("outside-arr", false)]
    [InlineData("Outside-Arr", true)]
    public async Task TrackerRetryExclusionUsesLiteralNativeCategory(string excluded, bool expected)
    {
        _settings.Maintenance.ExcludedCategories = [excluded];
        (await Recover(DateTimeOffset.UtcNow)).Should().Be(expected);
        _client.Verify(c => c.ReannounceTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), expected ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedOrUncertainRequestsRetainCooldown(bool throws)
    {
        if (throws) _client.Setup(c => c.ReannounceTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ThrowsAsync(new IOException());
        else _client.Setup(c => c.ReannounceTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var now = DateTimeOffset.UtcNow;
        (await Recover(now)).Should().BeTrue();
        (await Recover(now.AddMinutes(1))).Should().BeFalse();
        _decisions[0].State.Should().Be("unknown");
    }

    [Theory]
    [InlineData("tracker.example", "client", "alternate.example", true)]
    [InlineData("sub.tracker.example", "client", "alternate.example", true)]
    [InlineData("sub.tracker.example", "client", "sub.alternate.example", false)]
    [InlineData("unrelated.example", "client", "alternate.example", false)]
    [InlineData("sub.tracker.example", "other-client", "alternate.example", false)]
    public async Task ResumeProofHonorsExistingPrimaryCooldownForNewExplicitAliases(string originalHost, string scopedClient, string host, bool held)
    {
        var now = DateTimeOffset.UtcNow;
        _config.Trackers = [new() { ClientIds = ["client"], Uri = "tracker.example" }];
        _trackers[0].Url = $"https://{originalHost}/announce";
        (await Recover(now)).Should().BeTrue();
        _config.Trackers = [new() { ClientIds = [scopedClient], Uri = "tracker.example", Aliases = ["alternate.example"] }];
        _torrent.State = "pausedUP";
        _trackers[0].Url = $"https://{host}/announce";
        _trackers[0].Status = 2;
        _trackers[0].Msg = "";
        // The alias-only torrent has not yet been inspected by TrackerRecovery, so no alias cooldown key exists.
        MaintenancePersistence.Read<TrackerRetryState>(_db, MaintenancePersistence.Key("client", host, "tracker-announce-cooldown")).NextAttempt.Should().BeNull();
        var proof = new TrackerObservation.ResumeProof(_torrent, _trackers);
        TrackerRecovery.ResumeCooldownActive(_db, _config, _torrent, _trackers, now.AddMinutes(1)).Should().Be(held);
        proof.Allows(_db, _config, _torrent, null, now.AddMinutes(1)).Should().Be(!held);
        proof.Allows(_db, _config, _torrent, null, now.AddMinutes(10)).Should().BeTrue();
        _torrent.State = "stalledUP";
        _torrent.Hash = "alias-torrent";
        _trackers[0].Status = 4;
        _trackers[0].Msg = "Connection timed out";
        (await Recover(now.AddMinutes(1))).Should().Be(!held);
    }

    [Fact]
    public async Task OwnedPauseOutsideArrResumesOnlyAfterLimitsAndStoragePermit()
    {
        _torrent.State = "pausedUP";
        await Recover(DateTimeOffset.UtcNow);
        _client.Verify(c => c.ResumeTorrentsAsync(It.Is<List<string>>(hashes => hashes.Count == 1 && hashes[0] == "hash"), It.IsAny<CancellationToken>()), Times.Never());
        MaintenancePersistence.Write(_db, MaintenancePersistence.Key("client", "hash", "routine-pause"), new PauseAttribution { Owned = true, AddedOn = 1 });
        _decisions[0].NativeStopLimitRisk = true;
        await Recover(DateTimeOffset.UtcNow);
        _decisions[0].NativeStopLimitRisk = false; _torrent.Tags = "qBitrr-free_space_paused";
        await Recover(DateTimeOffset.UtcNow);
        _client.Verify(c => c.ResumeTorrentsAsync(It.Is<List<string>>(hashes => hashes.Count == 1 && hashes[0] == "hash"), It.IsAny<CancellationToken>()), Times.Never());
        _torrent.Tags = "";
        await Recover(DateTimeOffset.UtcNow);
        _client.Verify(c => c.ResumeTorrentsAsync(It.Is<List<string>>(hashes => hashes.Count == 1 && hashes[0] == "hash"), It.IsAny<CancellationToken>()), Times.Once());
        _decisions[0].State.Should().Be("unknown");
    }

    [Theory]
    [InlineData("cooldown", false)]
    [InlineData("permanent-rejection", false)]
    [InlineData("unchanged", true)]
    public async Task TrackerRecoveryResumeRechecksTrackerAfterClaim(string scenario, bool allowed)
    {
        _torrent.State = "pausedUP";
        MaintenancePersistence.Write(_db, MaintenancePersistence.Key("client", "hash", "routine-pause"), new PauseAttribution { Owned = true, AddedOn = 1 });
        var now = DateTimeOffset.UtcNow;
        var postClaim = false;
        _client.Setup(c => c.GetTorrentTrackersAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            postClaim = TorrentStateCommands.PendingCommand(_db, _torrent) != null;
            return [new TorrentTracker { Url = "https://tracker.example/announce", Status = 4,
                Msg = postClaim && scenario == "permanent-rejection" ? "invalid passkey" : "Connection timed out",
                MinAnnounce = postClaim && scenario == "cooldown" ? now.AddHours(1).ToUnixTimeSeconds() : null }];
        });
        await Recover(now);
        _client.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), allowed ? Times.Once() : Times.Never());
        postClaim.Should().BeTrue();
    }

    [Fact]
    public async Task ObservedResumeReleasesPauseOwnershipBeforeALaterManualPause()
    {
        var key = MaintenancePersistence.Key("client", "hash", "routine-pause");
        MaintenancePersistence.Write(_db, key, new PauseAttribution { Owned = true, AddedOn = 1 });
        await Recover(DateTimeOffset.UtcNow);
        MaintenancePersistence.Read<PauseAttribution>(_db, key).Owned.Should().BeFalse();
        _torrent.State = "pausedUP";
        await Recover(DateTimeOffset.UtcNow);
        _client.Verify(c => c.ResumeTorrentsAsync(It.Is<List<string>>(hashes => hashes.Count == 1 && hashes[0] == "hash"), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task ReaddedTorrentHasIndependentRetryBudgetButRetainsSharedTrackerCooldown()
    {
        var now = DateTimeOffset.UtcNow;
        await Recover(now);
        _torrent.AddedOn = 2;
        (await Recover(now.AddMinutes(1))).Should().BeFalse();
        (await Recover(now.AddMinutes(10))).Should().BeTrue();
        var retry = MaintenancePersistence.Read<TrackerRetryState>(_db, MaintenancePersistence.Key("client", _torrent.Hash, "tracker-retry"));
        retry.AddedOn.Should().Be(2);
        retry.Attempts.Should().Be(1);
        _torrent.ClientInstanceId = "another-client";
        _config.TorrentClients["another-client"] = _settings;
        _registry.Setup(r => r.GetClient("another-client")).Returns(_client.Object);
        (await Recover(now.AddMinutes(1))).Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HealthyConfiguredAlternateAvoidsUnnecessaryAnnounce(bool equivalent)
    {
        _config.Trackers = [new() { ClientIds = ["client"], Uri = "tracker.example", Aliases = equivalent ? ["alternate.example"] : [] }];
        _trackers.Add(new() { Url = "https://alternate.example/announce", Status = 2 });
        (await Recover(DateTimeOffset.UtcNow)).Should().Be(!equivalent);
        _client.Verify(c => c.ReannounceTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), equivalent ? Times.Never() : Times.Once());
    }

    [Fact]
    public async Task SharedAliasCooldownIsCommittedBeforeNativeRequest()
    {
        var now = DateTimeOffset.UtcNow;
        _config.Trackers = [new() { ClientIds = ["client"], Uri = "tracker.example", Aliases = ["alternate.example"] }];
        _client.Setup(c => c.ReannounceTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            _db.Database.CurrentTransaction.Should().BeNull();
            foreach (var host in new[] { "tracker.example", "alternate.example" })
                MaintenancePersistence.Read<TrackerRetryState>(_db, MaintenancePersistence.Key("client", host, "tracker-announce-cooldown")).NextAttempt.Should().Be(now.AddMinutes(10));
            return true;
        });
        (await Recover(now)).Should().BeTrue();
    }

    [Fact]
    public async Task CancelledRequestRetainsCooldown()
    {
        using var cts = new CancellationTokenSource();
        _client.Setup(c => c.ReannounceTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .Returns<List<string>, CancellationToken>((_, _) => { cts.Cancel(); throw new OperationCanceledException(cts.Token); });
        var now = DateTimeOffset.UtcNow;
        await Assert.ThrowsAsync<OperationCanceledException>(() => Recover(now, ct: cts.Token));
        (await Recover(now.AddMinutes(1))).Should().BeFalse();
    }

    public void Dispose() => _db.Dispose();
}
