using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public class MaintenanceActionConcurrencyTests
{
    private static MaintenanceAction Action(MaintenanceActionKind kind, string hash = "hash", string client = "client", string tag = "torrentarr-one") =>
        new() { Kind = kind, TorrentHash = hash, ClientInstanceId = client, Arguments = new() { ["tag"] = tag } };

    [Fact]
    public void IndependentActionsDoNotConflict()
    {
        Assert.False(MaintenanceCoordinator.ActionsConflict(Action(MaintenanceActionKind.Resume), Action(MaintenanceActionKind.Resume, "other")));
        Assert.False(MaintenanceCoordinator.ActionsConflict(Action(MaintenanceActionKind.Resume), Action(MaintenanceActionKind.Resume, client: "other")));
        Assert.False(MaintenanceCoordinator.ActionsConflict(Action(MaintenanceActionKind.AddTag), Action(MaintenanceActionKind.RemoveTag, tag: "torrentarr-two")));
    }

    [Fact]
    public void IncompatibleActionsConflict()
    {
        Assert.True(MaintenanceCoordinator.ActionsConflict(Action(MaintenanceActionKind.Resume), Action(MaintenanceActionKind.ParkTorrent)));
        Assert.True(MaintenanceCoordinator.ActionsConflict(Action(MaintenanceActionKind.AddTag), Action(MaintenanceActionKind.RemoveTag, tag: "qBitrr-one")));
        Assert.True(MaintenanceCoordinator.ActionsConflict(Action(MaintenanceActionKind.DeleteContent), Action(MaintenanceActionKind.RecycleContent, "other", "other")));
    }
}
