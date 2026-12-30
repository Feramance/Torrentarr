using FluentAssertions;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class LidarrTrackStageTests
{
    [Fact]
    public void PreservesNativeOrderAndIndividualFileEvidenceAcrossArtists()
    {
        using var stage = new LidarrTrackStage();
        stage.Append([
            new Track { Id = 20, ArtistId = 1, AlbumId = 3, TrackNumber = "A1", Title = "one", Duration = 1200, HasFile = true, TrackFileId = 10 },
            new Track { Id = 8, ArtistId = 1, AlbumId = 4, TrackNumber = null, Title = "two", TrackFileId = 0 }
        ], default);
        stage.Append([new Track { Id = 2, ArtistId = 2, AlbumId = 7, HasFile = false, TrackFileId = 0 }], default);
        stage.Count.Should().Be(3);
        stage.Read(default).Select(t => t.Id).Should().Equal(20, 8, 2);
        stage.Read(default).Select(t => t.Id).Should().BeEquivalentTo(new[] { 20, 8, 2 });
        var album = stage.Read(default, 3).Should().ContainSingle().Which;
        album.Should().Be(new LidarrTrackStage.Row(20, 1, 3, "A1", "one", 1200, true, 10, true));
        stage.Read(default, 4).Should().ContainSingle().Which.HasVerifiedFileState.Should().BeFalse();
        stage.Read(default, 7).Should().ContainSingle().Which.HasVerifiedFileState.Should().BeTrue();
        stage.Read(default, 99).Should().BeEmpty();
    }

    [Fact]
    public async Task JoinsStoredAndNativeRowsWithoutLosingLegacyKeyOrTrackedValues()
    {
        using var stage = new LidarrTrackStage();
        static async IAsyncEnumerable<TrackFilesModel> Existing()
        {
            await Task.Yield();
            yield return new() { EntryId = 0, ArrId = 20, AlbumId = 4, ArrInstance = "fixture", Title = "legacy key" };
            yield return new() { EntryId = 2, ArrId = 0, AlbumId = 3, ArrInstance = "fixture" };
            yield return new() { EntryId = 3, ArrId = 8, AlbumId = 4, ArrInstance = "fixture", Title = "old" };
        }
        await stage.SnapshotExistingAsync(Existing(), new Dictionary<int, TrackFilesModel>
        {
            [3] = new() { EntryId = 3, ArrId = 8, AlbumId = 4, ArrInstance = "fixture", Title = "tracked" }
        }, default);
        stage.Append([new Track { Id = 8, AlbumId = 1 }, new Track { Id = 20, AlbumId = 1 }, new Track { Id = 99 }], default);
        stage.ExistingCount.Should().Be(3);
        stage.ExistingForAlbums([4]).Should().Be(2);
        stage.PrepareJoins();
        var old = stage.ReadExisting(default).ToList();
        old.Select(row => row.Existing.EntryId).Should().Equal(0, 2, 3);
        old[0].Incoming!.Value.Id.Should().Be(20);
        old[1].Incoming.Should().BeNull();
        old[2].Existing.Title.Should().Be("tracked");
        var incoming = stage.ReadIncoming(default).ToList();
        incoming.Select(row => row.Incoming.Id).Should().Equal(8, 20, 99);
        incoming.Select(row => row.ExistingEntryId).Should().Equal(3, 0, null);
    }

    [Fact]
    public async Task DuplicateStoredNativeIdsAreRejectedOnlyAtTheValidatedJoinBoundary()
    {
        using var stage = new LidarrTrackStage();
        static async IAsyncEnumerable<TrackFilesModel> Existing()
        {
            await Task.Yield();
            yield return new() { EntryId = 1, ArrId = 20, AlbumId = 4, ArrInstance = "fixture" };
            yield return new() { EntryId = 2, ArrId = 20, AlbumId = 4, ArrInstance = "fixture" };
        }
        await stage.SnapshotExistingAsync(Existing(), new Dictionary<int, TrackFilesModel>(), default);
        stage.ExistingCount.Should().Be(2);
        stage.ExistingForAlbums([4]).Should().Be(2);
        FluentActions.Invoking(stage.PrepareJoins).Should().Throw<Microsoft.Data.Sqlite.SqliteException>();
    }

    [Fact]
    public void DuplicateLateArtistInventoryRollsBackItsEntireStageAndNeverLooksComplete()
    {
        using var stage = new LidarrTrackStage();
        stage.Append([new Track { Id = 17 }], default);
        FluentActions.Invoking(() => stage.Append([new Track { Id = 18 }, new Track { Id = 17 }], default))
            .Should().Throw<IOException>();
        stage.Count.Should().Be(1);
        stage.Read(default).Select(t => t.Id).Should().Equal(17);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        FluentActions.Invoking(() => stage.Append([new Track { Id = 19 }], cancelled.Token)).Should().Throw<OperationCanceledException>();
        stage.Read(default).Select(t => t.Id).Should().Equal(17);
    }
}
