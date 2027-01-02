using FluentAssertions;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class NativeCategoryScopeTests
{
    [Theory]
    [InlineData("Movies/Child", "Movies/Child", true)]
    [InlineData("Movies/Child", "Movies/Child/Sub", true)]
    [InlineData("Movies/Child", "Movies/ Child", false)]
    [InlineData("Movies", "Movies /Child", false)]
    [InlineData("Movies", "movies", false)]
    public void ManagedMaintenanceAndAggregateUseRawNativeCategory(string configured, string actual, bool expected)
    {
        var config = new TorrentarrConfig();
        var client = new TorrentClientInstanceConfig { MatchSubcategories = true, ManagedCategories = [configured] };
        config.TorrentClients["one"] = client;
        var torrent = new TorrentInfo { Category = actual, ClientInstanceId = "one" };

        MaintenanceCoordinator.IsCategoryAndTagInScope(torrent, client, config).Should().Be(expected);
        CategorySeedingApiResolver.SelectAggregateTorrents([torrent], configured, matchSubcategories: true)
            .Should().HaveCount(expected ? 1 : 0);
    }

    [Theory]
    [InlineData("Movies/ Child", "Movies/ Child", true)]
    [InlineData("Movies/ Child", "Movies/Child", false)]
    [InlineData("Movies/ Child", "movies/ Child", false)]
    [InlineData("", "", true)]
    public void ExplicitMaintenanceInclusionAndExclusionPreserveExactRawNativeNames(string configured, string actual, bool matches)
    {
        var config = new TorrentarrConfig();
        var client = new TorrentClientInstanceConfig { Maintenance = new() { Scope = "explicit", ExplicitCategories = [configured] } };
        var torrent = new TorrentInfo { Category = actual };
        var policy = new MaintenanceOperationPolicy { IncludedCategories = [configured] };
        client.Maintenance.Operations[nameof(MaintenanceOperation.UnregisteredCleanup)] = policy;

        MaintenanceCoordinator.IsCategoryAndTagInScope(torrent, client, config).Should().Be(matches);
        MaintenanceCoordinator.IsOperationScope(torrent, client.Maintenance, MaintenanceOperation.UnregisteredCleanup).Should().Be(matches);

        client.Maintenance.Scope = "all";
        client.Maintenance.ExcludedCategories = [configured];
        policy.IncludedCategories = [];
        policy.ExcludedCategories = [configured];
        MaintenanceCoordinator.IsCategoryAndTagInScope(torrent, client, config).Should().Be(!matches);
        MaintenanceCoordinator.IsOperationScope(torrent, client.Maintenance, MaintenanceOperation.UnregisteredCleanup).Should().Be(!matches);
    }
}
