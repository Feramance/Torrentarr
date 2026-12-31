using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Newtonsoft.Json;
using Microsoft.EntityFrameworkCore;
using Moq;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public class TorrentTagMigrationTests
{
    private static readonly string Hash = new('a', 40);
    private static readonly string OtherHash = new('b', 40);
    private const string Ignore = "QBITRR-ignored";
    private const string Custom = "qBitrr-Custom";
    private const string Unused = "qbitrr-unused";
    private const string Destination = "torrentarr-custom";

    [Theory]
    [InlineData("qBitrr-allowed_seeding", true)]
    [InlineData("QBITRR-allowed_stalled", true)]
    [InlineData("qBitrr-free_space_paused", true)]
    [InlineData("qBitrr-hnr_active", true)]
    [InlineData("qBitrr-imported", true)]
    [InlineData("qBitrr-ignored", false)]
    [InlineData("qBitrr-recovery-hold", false)]
    [InlineData("qBitrr-Custom", false)]
    [InlineData("torrentarr-allowed_seeding", false)]
    public void AutomaticMigrationRecognizesOnlyManagedAutomationNames(string tag, bool expected)
        => Assert.Equal(expected, TorrentTagMigration.IsAutomaticTag(tag));

    [Theory]
    [InlineData("managed", true, true, false, false, true)]
    [InlineData("managed", true, true, true, false, false)]
    [InlineData("managed", true, true, false, true, false)]
    [InlineData("other", true, true, false, false, false)]
    [InlineData("unmanagedArr", true, true, false, false, false)]
    [InlineData("searchOnly", true, true, false, false, false)]
    [InlineData("arr", true, true, false, false, true)]
    [InlineData("managed", false, true, false, false, false)]
    [InlineData("managed", true, false, false, false, false)]
    public void AutomaticMigrationRequiresCurrentManagedScope(string category, bool hasCategory, bool hasTags,
        bool ignored, bool tagless, bool expected)
    {
        var config = new TorrentarrConfig();
        config.Settings.Tagless = tagless;
        config.TorrentClients["client"] = new() { Host = "fixture", ManagedCategories = ["managed"] };
        config.TorrentClients["other"] = new() { Host = "other", ManagedCategories = ["other"] };
        config.ArrInstances["Radarr-Unmanaged"] = new() { Category = "unmanagedArr", Managed = false, URI = "http://fixture" };
        config.ArrInstances["Radarr-SearchOnly"] = new() { Category = "searchOnly", SearchOnly = true, URI = "http://fixture" };
        config.ArrInstances["Radarr-Managed"] = new() { Category = "arr", URI = "http://fixture" };
        var torrent = new TorrentInfo { Hash = Hash, AddedOn = 123 };
        if (hasCategory) torrent.Category = category;
        if (hasTags) torrent.Tags = ignored ? Ignore : "qBitrr-hnr_active";
        Assert.Equal(expected, LegacyTagMigrationService.Eligible(config, "client", torrent));
        config.TorrentClients["client"].Disabled = true;
        Assert.False(LegacyTagMigrationService.Eligible(config, "client", torrent));
    }

    [Theory]
    [InlineData("unchanged")]
    [InlineData("moved")]
    [InlineData("ignored")]
    [InlineData("unbound")]
    public async Task AutomaticMigrationPreservesManualTagsAndRevalidatesScopeBeforeRemovingAlias(string change)
    {
        await using var db = CreateDatabase();
        var client = CreateClient(out var inventory, out var assignments, out var calls);
        const string old = "qBitrr-hnr_active";
        inventory.Add(old);
        assignments[Hash] = [old, Custom];
        assignments[OtherHash] = [old, Ignore];
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new() { Host = "fixture", ManagedCategories = ["managed"] };
        var binding = change == "unbound" ? null : new string('A', 64);
        TorrentInfo Row(string hash)
        {
            var migrated = assignments[hash].Contains(TorrentTags.HnrActive);
            return new TorrentInfo
            {
                Hash = hash,
                AddedOn = 123,
                Category = migrated && change == "moved" ? "unmanaged" : "managed",
                Tags = string.Join(", ", assignments[hash]) + (migrated && change == "ignored" ? "," + Ignore : ""),
                EndpointBinding = binding
            };
        }
        client.Setup(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync(() => assignments.Keys.Select(Row).ToList());
        client.Setup(c => c.GetTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((string hash, CancellationToken _) => Row(hash));
        var result = await TorrentTagMigration.ApplyAsync("client", client.Object, new HashSet<string>(), db, default,
            endpointBinding: binding, automaticScope: torrent => LegacyTagMigrationService.Eligible(config, "client", torrent));
        Assert.Equal(change == "unchanged", result.Error == null);
        Assert.Equal(change != "unbound", assignments[Hash].Contains(TorrentTags.HnrActive));
        Assert.Equal(change != "unchanged", assignments[Hash].Contains(old));
        Assert.Contains(Custom, assignments[Hash]);
        Assert.True(assignments[OtherHash].SetEquals([old, Ignore]));
        Assert.Contains(old, inventory); // Never delete the shared client tag definition.
        Assert.Equal(change == "unchanged", calls.Contains("remove"));
        if (change == "unbound") Assert.Empty(calls);
    }

    [Theory]
    [InlineData("readded-during-read")]
    [InlineData("ignored-during-read")]
    [InlineData("endpoint-during-read")]
    [InlineData("canonical-lost-during-write")]
    [InlineData("changed-config-during-write")]
    [InlineData("superseded-command-during-write")]
    [InlineData("newer-canonical-ownership")]
    [InlineData("prior-canonical-ownership")]
    [InlineData("readded-during-write")]
    [InlineData("newer-legacy-ownership-during-write")]
    [InlineData("superseded-command-after-write")]
    [InlineData("newer-legacy-ownership")]
    [InlineData("unchanged")]
    public async Task MigrationRechecksIncarnationTagsAndOwnershipAfterJournalAccess(string scenario)
    {
        var interceptor = new OwnershipInterception();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").AddInterceptors(interceptor).Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var client = CreateClient(out _, out var assignments, out var calls);
        assignments[Hash] = [Custom]; assignments.Remove(OtherHash);
        var added = 123L;
        var binding = "current-endpoint";
        var staged = false;
        var changed = false;
        var configChanged = false;
        var legacyKey = MaintenancePersistence.Key("client", Hash, "tag:" + Custom.ToUpperInvariant());
        var canonicalKey = MaintenancePersistence.Key("client", Hash, "tag:" + Destination.ToUpperInvariant());
        var scope = TagAssignmentCommands.Scope("client");
        var commandKey = MaintenancePersistence.Key(scope, Hash, "tag-command:" + Destination.ToUpperInvariant());
        var original = new TagAssignmentReceipt { Owned = true, AddedOn = 123, Tag = Custom, EndpointBinding = "current-endpoint" };
        MaintenancePersistence.Write(db, legacyKey, original);
        var priorCanonical = new TagAssignmentReceipt { Owned = true, AddedOn = 77, EndpointBinding = "previous-endpoint", Tag = Destination };
        if (scenario == "prior-canonical-ownership") MaintenancePersistence.Write(db, canonicalKey, priorCanonical);
        client.Setup(c => c.GetTorrentAsync(Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (staged && !changed && scenario == "superseded-command-after-write")
            {
                changed = true;
                db.Database.ExecuteSqlInterpolated($"UPDATE torrentarr_maintenance_state SET Data={JsonConvert.SerializeObject(new TagAssignmentCommands.Receipt("newer", "migrate", Destination, Custom, DateTime.UtcNow.Ticks, "dispatching"))} WHERE Key={commandKey}");
            }
            return new TorrentInfo { Hash = Hash, AddedOn = added, Tags = string.Join(", ", assignments[Hash]), EndpointBinding = binding };
        });
        client.Setup(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((List<string> hashes, List<string> names, CancellationToken _) =>
            {
                calls.Add("remove"); assignments[Hash].ExceptWith(names); return true;
            });
        void ConfirmTarget()
        {
            if (configChanged) throw new BackgroundOperationException("Client settings changed.");
        }
        static bool HasKey(DbCommand command, string key) => command.Parameters.Cast<DbParameter>().Any(p => Equals(p.Value, key));
        static void SetRaw(DbCommand command, string key, string json)
        {
            using var sql = command.Connection!.CreateCommand(); sql.Transaction = command.Transaction;
            sql.CommandText = "UPDATE torrentarr_maintenance_state SET Data=$data WHERE Key=$key";
            var keyParam = sql.CreateParameter(); keyParam.ParameterName = "$key"; keyParam.Value = key; sql.Parameters.Add(keyParam);
            var dataParam = sql.CreateParameter(); dataParam.ParameterName = "$data"; dataParam.Value = json; sql.Parameters.Add(dataParam);
            Assert.Equal(1, sql.ExecuteNonQuery());
        }
        interceptor.BeforeRead = command =>
        {
            if (changed || !HasKey(command, legacyKey) || !calls.Contains("add")) return;
            if (scenario == "readded-during-read") { changed = true; added++; }
            else if (scenario == "ignored-during-read") { changed = true; assignments[Hash].Add(TorrentTags.Ignored); }
            else if (scenario == "endpoint-during-read") { changed = true; binding = "new-endpoint"; }
        };
        interceptor.BeforeWrite = command =>
        {
            if (changed || !calls.Contains("add")) return;
            if (scenario == "newer-legacy-ownership" && HasKey(command, legacyKey) && calls.Contains("remove"))
            {
                changed = true;
                SetRaw(command, legacyKey, JsonConvert.SerializeObject(new TagAssignmentReceipt { Owned = true, AddedOn = 999, EndpointBinding = "new-endpoint", Tag = Custom }));
            }
        };
        interceptor.AfterWrite = command =>
        {
            if (changed || !HasKey(command, canonicalKey) || !calls.Contains("add")) return;
            staged = true;
            if (scenario == "canonical-lost-during-write") { changed = true; assignments[Hash].Remove(Destination); }
            else if (scenario == "changed-config-during-write") { changed = true; configChanged = true; }
            else if (scenario is "readded-during-write" or "prior-canonical-ownership") { changed = true; added++; }
            else if (scenario == "newer-legacy-ownership-during-write")
            {
                changed = true;
                SetRaw(command, legacyKey, JsonConvert.SerializeObject(new TagAssignmentReceipt { Owned = true, AddedOn = 999, EndpointBinding = "new-endpoint", Tag = Custom }));
            }
            else if (scenario == "newer-canonical-ownership")
            {
                changed = true;
                SetRaw(command, canonicalKey, JsonConvert.SerializeObject(new TagAssignmentReceipt { Owned = true, AddedOn = 999, EndpointBinding = "new-endpoint", Tag = Destination }));
            }
            else if (scenario == "superseded-command-during-write")
            {
                changed = true;
                SetRaw(command, commandKey, JsonConvert.SerializeObject(new TagAssignmentCommands.Receipt("newer", "migrate", Destination, Custom, DateTime.UtcNow.Ticks, "dispatching")));
            }
        };
        var migrate = () => TorrentTagMigration.ApplyAsync("client", client.Object, new HashSet<string> { Custom }, db, default, ConfirmTarget, scope, "current-endpoint");
        if (scenario == "changed-config-during-write") await Assert.ThrowsAsync<BackgroundOperationException>(migrate);
        else
        {
            var result = await migrate();
            Assert.Equal(scenario == "unchanged", result.Error == null);
        }
        interceptor.BeforeRead = null; interceptor.BeforeWrite = null; interceptor.AfterWrite = null;
        var legacy = MaintenancePersistence.Read<TagAssignmentReceipt>(db, legacyKey);
        var canonical = MaintenancePersistence.Read<TagAssignmentReceipt>(db, canonicalKey);
        Assert.Equal(scenario != "unchanged", changed);
        if (scenario is "unchanged" or "newer-legacy-ownership")
        {
            Assert.Contains("remove", calls); Assert.DoesNotContain(Custom, assignments[Hash]);
            Assert.True(canonical.Matches(123, "current-endpoint", Destination));
            Assert.Equal(scenario == "newer-legacy-ownership", legacy.Owned);
            if (scenario == "newer-legacy-ownership") Assert.True(legacy.Matches(999, "new-endpoint", Custom));
        }
        else
        {
            Assert.DoesNotContain("remove", calls); Assert.Contains(Custom, assignments[Hash]);
            if (scenario == "newer-legacy-ownership-during-write") Assert.True(legacy.Matches(999, "new-endpoint", Custom));
            else Assert.True(legacy.Matches(123, "current-endpoint", Custom));
            if (scenario == "newer-canonical-ownership") Assert.True(canonical.Matches(999, "new-endpoint", Destination));
            else if (scenario == "prior-canonical-ownership")
                Assert.Equal(JsonConvert.SerializeObject(priorCanonical), await db.MaintenanceState.AsNoTracking().Where(row => row.Key == canonicalKey).Select(row => row.Data).SingleAsync());
            else Assert.False(canonical.Owned);
        }
    }

    [Fact]
    public async Task UncertainLegacyRemovalRetainsDurableTransferWithoutBlindReplay()
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var client = CreateClient(out _, out var assignments, out var calls);
        assignments[Hash] = [Custom]; assignments.Remove(OtherHash);
        const string binding = "endpoint";
        var scope = TagAssignmentCommands.Scope("client");
        var legacyKey = MaintenancePersistence.Key("client", Hash, "tag:" + Custom.ToUpperInvariant());
        var canonicalKey = MaintenancePersistence.Key("client", Hash, "tag:" + Destination.ToUpperInvariant());
        var commandKey = MaintenancePersistence.Key(scope, Hash, "tag-command:" + Destination.ToUpperInvariant());
        MaintenancePersistence.Write(db, legacyKey, new TagAssignmentReceipt { Owned = true, AddedOn = 123, Tag = Custom, EndpointBinding = binding });
        client.Setup(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("Reply lost."));
        Task<TagMigrationResult> RunMigration() => TorrentTagMigration.ApplyAsync("client", client.Object, new HashSet<string> { Custom }, db, default,
            scope: scope, endpointBinding: binding);
        await Assert.ThrowsAsync<IOException>(RunMigration);
        Assert.Contains(Custom, assignments[Hash]); Assert.Contains(Destination, assignments[Hash]);
        Assert.True(MaintenancePersistence.Read<TagAssignmentReceipt>(db, legacyKey).Matches(123, binding, Custom));
        Assert.True(MaintenancePersistence.Read<TagAssignmentReceipt>(db, canonicalKey).Matches(123, binding, Destination));
        var receipt = JsonConvert.DeserializeObject<TagAssignmentCommands.Receipt>(await db.MaintenanceState.AsNoTracking()
            .Where(row => row.Key == commandKey).Select(row => row.Data).SingleAsync())!;
        Assert.Equal("uncertain", receipt.Stage);
        Assert.NotNull((await RunMigration()).Error);
        client.Verify(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once());
        MaintenancePersistence.Write(db, commandKey, receipt with { RecordedAt = DateTime.UtcNow.AddMinutes(-2).Ticks });
        client.Setup(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((List<string> hashes, List<string> names, CancellationToken _) => { assignments[Hash].ExceptWith(names); return true; });
        Assert.Null((await RunMigration()).Error);
        Assert.DoesNotContain(Custom, assignments[Hash]); Assert.Contains(Destination, assignments[Hash]);
        Assert.Equal(1, calls.Count(call => call == "add"));
        Assert.False(MaintenancePersistence.Read<TagAssignmentReceipt>(db, legacyKey).Owned);
        Assert.True(MaintenancePersistence.Read<TagAssignmentReceipt>(db, canonicalKey).Matches(123, binding, Destination));
    }

    private sealed class OwnershipInterception : DbCommandInterceptor
    {
        internal Action<DbCommand>? BeforeRead, BeforeWrite, AfterWrite;
        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        { BeforeRead?.Invoke(command); return result; }
        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        { BeforeWrite?.Invoke(command); return result; }
        public override int NonQueryExecuted(DbCommand command, CommandExecutedEventData eventData, int result)
        { AfterWrite?.Invoke(command); return result; }
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        { BeforeWrite?.Invoke(command); return ValueTask.FromResult(result); }
        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        { AfterWrite?.Invoke(command); return ValueTask.FromResult(result); }
    }

    [Fact]
    public async Task MigrationCopiesVerifiedAssignmentsWithoutDeletingGlobalAliases()
    {
        await using var db = CreateDatabase();
        var client = CreateClient(out var inventory, out var torrents, out var calls);
        MaintenancePersistence.Write(db, MaintenancePersistence.Key("client", Hash, "tag:" + Custom.ToUpperInvariant()),
            new TagAssignmentReceipt { Owned = true, AddedOn = 123 });
        var result = await Run(client, db);

        Assert.Null(result.Error);
        Assert.Equal(2, result.TagsMigrated);
        Assert.Equal(1, result.TorrentsUpdated);
        Assert.Equal(["create", "add", "remove", "add", "remove", "remove"], calls);
        Assert.Contains(Ignore, inventory);
        Assert.Contains(Custom, inventory);
        Assert.Contains(Unused, inventory);
        Assert.Contains(TorrentTags.Ignored, inventory);
        Assert.True(torrents[Hash].SetEquals(["favorite", TorrentTags.Ignored, Destination]));
        Assert.True(torrents[OtherHash].SetEquals([Destination]));
        Assert.True(MaintenancePersistence.Read<TagAssignmentReceipt>(db,
            MaintenancePersistence.Key("client", Hash, "tag:" + Destination.ToUpperInvariant())).Owned);
        Assert.False(MaintenancePersistence.Read<TagAssignmentReceipt>(db,
            MaintenancePersistence.Key("client", OtherHash, "tag:" + Destination.ToUpperInvariant())).Owned);

        Assert.Equal(new TagMigrationResult("client", 0, 0), await Run(client, db));
        Assert.Equal(6, calls.Count);
    }

    [Fact]
    public async Task MigrationDoesNotClaimPreexistingCanonicalTag()
    {
        await using var db = CreateDatabase();
        var client = CreateClient(out _, out var assignments, out _);
        assignments[Hash].Add(Destination); // Explicitly assigned by the user.
        MaintenancePersistence.Write(db, MaintenancePersistence.Key("client", Hash, "tag:" + Custom.ToUpperInvariant()),
            new TagAssignmentReceipt { Owned = true, AddedOn = 123 });
        Assert.Null((await Run(client, db)).Error);
        Assert.Contains(Destination, assignments[Hash]);
        Assert.DoesNotContain(Custom, assignments[Hash]);
        Assert.False(MaintenancePersistence.Read<TagAssignmentReceipt>(db,
            MaintenancePersistence.Key("client", Hash, "tag:" + Destination.ToUpperInvariant())).Owned);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("previous-endpoint", false)]
    [InlineData("current-endpoint", true)]
    public async Task MigrationTransfersOnlyExactEndpointOwnership(string? previousEndpoint, bool expected)
    {
        await using var db = CreateDatabase();
        var client = CreateClient(out _, out var assignments, out _);
        var previousKey = MaintenancePersistence.Key("client", Hash, "tag:" + Custom.ToUpperInvariant());
        MaintenancePersistence.Write(db, previousKey,
            new TagAssignmentReceipt { Owned = true, AddedOn = 123, EndpointBinding = previousEndpoint, Tag = Custom });
        var result = await TorrentTagMigration.ApplyAsync("client", client.Object,
            new HashSet<string> { Ignore, Custom, Unused }, db, default, endpointBinding: "current-endpoint");

        Assert.Null(result.Error);
        Assert.Contains(Destination, assignments[Hash]);
        Assert.Equal(expected, MaintenancePersistence.Read<TagAssignmentReceipt>(db,
            MaintenancePersistence.Key("client", Hash, "tag:" + Destination.ToUpperInvariant())).Owned);
        Assert.Equal(!expected, MaintenancePersistence.Read<TagAssignmentReceipt>(db, previousKey).Owned);
    }

    [Fact]
    public async Task MigrationKeepsLegacyAssignmentWhenTorrentReaddedAfterCopy()
    {
        await using var db = CreateDatabase();
        var client = CreateClient(out _, out var assignments, out var calls);
        client.Setup(c => c.GetTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string hash, CancellationToken _) => new TorrentInfo
            {
                Hash = hash,
                Tags = string.Join(", ", assignments[hash]),
                AddedOn = hash == Hash && calls.Contains("add") ? 124 : 123
            });
        var result = await Run(client, db);
        Assert.NotNull(result.Error);
        Assert.Contains(Ignore, assignments[Hash]);
        Assert.Contains(Custom, assignments[Hash]);
    }

    [Fact]
    public async Task RetryAfterUnconfirmedRemovalReusesVerifiedAssignments()
    {
        await using var db = CreateDatabase();
        var client = CreateClient(out _, out var assignments, out var calls);
        client.Setup(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        Assert.NotNull((await Run(client, db)).Error);
        Assert.Contains(Ignore, assignments[Hash]);
        Assert.Contains(TorrentTags.Ignored, assignments[Hash]);
        client.Setup(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((List<string> hashes, List<string> names, CancellationToken _) =>
            {
                foreach (var hash in hashes) assignments[hash].ExceptWith(names);
                return true;
            });
        Assert.Null((await Run(client, db)).Error);
        Assert.Equal(2, calls.Count(call => call == "add"));
    }

    [Fact]
    public async Task ChangedTargetAfterCopyPreventsLegacyRemoval()
    {
        await using var db = CreateDatabase();
        var client = CreateClient(out _, out var assignments, out var calls);
        void ConfirmTarget()
        {
            if (calls.Contains("add"))
                throw new BackgroundOperationException("Client settings changed.");
        }

        await Assert.ThrowsAsync<BackgroundOperationException>(() => TorrentTagMigration.ApplyAsync("client",
            client.Object, new HashSet<string> { Ignore, Custom, Unused }, db, default, ConfirmTarget));
        Assert.Contains(Ignore, assignments[Hash]);
        Assert.DoesNotContain("remove", calls);
        Assert.Null((await Run(client, db)).Error);
    }

    [Theory]
    [InlineData("unconfirmed")]
    [InlineData("create-rejected")]
    [InlineData("add-rejected")]
    [InlineData("not-assigned")]
    [InlineData("read-failed")]
    public async Task MigrationKeepsLegacyTagsWhenCopyCannotBeVerified(string failure)
    {
        await using var db = CreateDatabase();
        var client = CreateClient(out var inventory, out var assignments, out var calls);
        if (failure == "unconfirmed") assignments[Hash].Add("qBitrr-new");
        if (failure == "create-rejected")
            client.Setup(c => c.CreateTagsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        if (failure is "add-rejected" or "not-assigned")
            client.Setup(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(failure == "not-assigned");
        if (failure == "read-failed")
        {
            client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new IOException("Unavailable"));
            await Assert.ThrowsAsync<IOException>(() => Run(client, db));
        }
        else Assert.NotNull((await Run(client, db)).Error);

        Assert.Contains(Ignore, inventory);
        Assert.Contains(Ignore, assignments[Hash]);
        Assert.DoesNotContain("delete", calls);
    }

    [Theory]
    [InlineData("qbitrr-ignored", "TORRENTARR-allowed_stalled")]
    [InlineData("torrentarr-ignored", "qBitrr-allowed_stalled")]
    public void ProtectionAndMarkerRemovalRecognizeBothFormats(string ignore, string marker)
    {
        var torrent = new TorrentInfo { Tags = $"favorite, {ignore}, {marker}" };
        Assert.True(torrent.IsAutomationExcluded());
        Assert.True(TorrentTags.Has(torrent.Tags, TorrentTags.AllowedStalled));
        if (marker != TorrentTags.AllowedStalled)
            Assert.Contains(marker, TorrentTags.ForRemoval(torrent.Tags, TorrentTags.AllowedStalled));
        Assert.Equal("qBitrr-favorite", TorrentTags.MatchAny("Torrentarr-favorite", ["qBitrr-favorite"]));
    }

    [Theory]
    [InlineData("keep", " keep ", "keep")]
    [InlineData("keep", "other, keep", "keep")]
    [InlineData("Keep", "KEEP, other", "KEEP")]
    [InlineData("torrentarr-favorite", "other, qBitrr-favorite ", "qBitrr-favorite")]
    [InlineData("keep", "other, another", null)]
    [InlineData("keep", " , ", null)]
    public void ConfiguredNativeTagListsMatchOnlyNormalizedExplicitEntries(string observed, string configured, string? expected)
        => Assert.Equal(expected, TorrentTags.MatchAny(observed, [configured]));

    private static Task<TagMigrationResult> Run(Mock<ITorrentClient> client, TorrentarrDbContext db) =>
        TorrentTagMigration.ApplyAsync("client", client.Object, new HashSet<string> { Ignore, Custom, Unused }, db, default);

    private static TorrentarrDbContext CreateDatabase() => new(new DbContextOptionsBuilder<TorrentarrDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static Mock<ITorrentClient> CreateClient(out List<string> inventory,
        out Dictionary<string, HashSet<string>> torrents, out List<string> calls)
    {
        var tags = inventory = [Ignore, Custom, Unused, "favorite", Destination];
        var assignments = torrents = new()
        {
            [Hash] = ["favorite", Ignore, Custom],
            [OtherHash] = [Custom, Destination],
        };
        var actions = calls = [];
        var client = new Mock<ITorrentClient>(MockBehavior.Strict);
        client.Setup(c => c.GetTagsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => tags.ToList());
        client.Setup(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync(() => assignments
            .Select(pair => new TorrentInfo { Hash = pair.Key, Tags = string.Join(", ", pair.Value), AddedOn = 123 }).ToList());
        client.Setup(c => c.CreateTagsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((List<string> names, CancellationToken _) =>
            {
                actions.Add("create");
                tags.AddRange(names);
                return true;
            });
        client.Setup(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((List<string> hashes, List<string> names, CancellationToken _) =>
            {
                actions.Add("add");
                foreach (var hash in hashes) assignments[hash].UnionWith(names);
                return true;
            });
        client.Setup(c => c.GetTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string hash, CancellationToken _) => assignments.TryGetValue(hash, out var value)
                ? new TorrentInfo { Hash = hash, Tags = string.Join(", ", value), AddedOn = 123 } : null);
        client.Setup(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((List<string> hashes, List<string> names, CancellationToken _) =>
            {
                actions.Add("remove");
                foreach (var hash in hashes)
                    foreach (var tag in names)
                    {
                        Assert.Contains(assignments[hash], current => !TorrentTags.IsLegacy(current) && TorrentTags.Equivalent(tag, current));
                        assignments[hash].Remove(tag);
                    }
                return true;
            });
        return client;
    }
}
