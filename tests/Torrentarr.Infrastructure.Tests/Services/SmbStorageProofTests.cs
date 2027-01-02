using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class SmbStorageProofTests
{
    private static readonly string Completed = Path.Combine(Path.GetTempPath(), "payload.mkv");
    private static readonly string Suffix = Completed + ".!qB";
    private static readonly FreeSpaceService.LinuxStorageMount Share = new("7", "0:42", "/", "/share", "cifs", "rw,serverino,cache=strict", "//fixture/share");
    private static readonly FreeSpaceService.LinuxStorageMount Root = new("1", "8:1", "/", "/", "ext4", "rw");

    [Fact]
    public void ManifestRetainsOriginalShareScopeAndRejectsReplacement()
    {
        FreeSpaceService.LinuxStorageMount current = Share;
        var scope = new MappedPayloadReferences.ReservationScope(["/share/folder"], default, TimeSpan.FromSeconds(30),
            allowSmb: true, smbResolver: _ => current);
        var manifest = new MappedPayloadReferences.DirectoryPayloadManifest("/share/folder", ["fixture"], scope,
            ("root", Share.Id, DateTime.UnixEpoch, null));
        Assert.True(scope.IsCurrent());
        current = Share with { Id = "8", Device = "0:43" };
        Assert.False(scope.IsCurrent());
        Assert.False(manifest.IsCurrent());
        Assert.Null(manifest.OverlapsFile("/share/alias"));
    }

    [Fact]
    public void StaleSuffixRequiresSameIdentityAndTwoExactDirectoryObservations()
    {
        var enumerations = 0;
        Assert.True(NativeFileStoragePaths.IsStaleCompletedAlias(Completed, [Completed, Suffix], _ => ("same", false),
            _ => { enumerations++; return [Completed]; }));
        Assert.Equal(2, enumerations);
    }

    [Fact]
    public void ForceSyncedAbsentSuffixRequiresStableCompletedIdentityAndTwoExactListings()
    {
        var enumerations = 0;
        Assert.True(NativeFileStoragePaths.IsStaleCompletedAlias(Completed, [Completed, Suffix],
            path => path == Suffix ? (null, true) : ("same", false), _ => { enumerations++; return [Completed]; }));
        Assert.Equal(2, enumerations);
        Assert.False(NativeFileStoragePaths.IsStaleCompletedAlias(Completed, [Completed, Suffix],
            path => path == Suffix ? (null, false) : ("same", false), _ => [Completed]));
        Assert.False(NativeFileStoragePaths.IsStaleCompletedAlias(Completed, [Completed, Suffix],
            _ => (null, true), _ => [Completed]));
        Assert.False(NativeFileStoragePaths.IsStaleCompletedAlias(Completed, [Completed, Suffix],
            path => path == Suffix ? (null, true) : ("same", false), _ => [Completed, Suffix]));
        Assert.Throws<IOException>(() => NativeFileStoragePaths.IsStaleCompletedAlias(Completed, [Completed, Suffix],
            path => path == Suffix ? throw new IOException("identity unavailable") : ("same", false), _ => [Completed]));
    }

    [Fact]
    public void GenuineDuplicateNamesAreNeverDismissedEvenIfHardlinked()
    {
        Assert.False(NativeFileStoragePaths.IsStaleCompletedAlias(Completed, [Completed, Suffix], _ => ("same", false), _ => [Completed, Suffix]));
        Assert.False(NativeFileStoragePaths.IsStaleCompletedAlias(Completed, [Completed, Suffix], _ => ("same", false),
            _ => [Completed, Completed + ".!QB"]));
        Assert.False(NativeFileStoragePaths.IsStaleCompletedAlias(Completed, [Completed, Suffix], _ => ("same", false),
            _ => [Completed, Completed.ToUpperInvariant()]));
    }

    [Fact]
    public void DifferentObjectOrChangingDirectoryEvidenceCannotDismissSuffix()
    {
        Assert.False(NativeFileStoragePaths.IsStaleCompletedAlias(Completed, [Completed, Suffix], p => (p, false), _ => [Completed]));
        var enumerations = 0;
        Assert.False(NativeFileStoragePaths.IsStaleCompletedAlias(Completed, [Completed, Suffix], _ => ("same", false),
            _ => ++enumerations == 1 ? [Completed] : [Completed, Suffix]));
        var identities = 0;
        Assert.False(NativeFileStoragePaths.IsStaleCompletedAlias(Completed, [Completed, Suffix], _ => (++identities == 3 ? "changed" : "same", false), _ => [Completed]));
    }

    [Theory]
    [InlineData("rw,serverino,cache=strict", true)]
    [InlineData("rw,serverino,cache=none", true)]
    [InlineData("rw,serverino,cache=loose", false)]
    [InlineData("rw,noserverino,cache=strict", false)]
    [InlineData("rw,serverino,noserverino,cache=strict", false)]
    [InlineData("rw,cache=strict", false)]
    public void ShareRequiresExplicitServerIdentityAndSafeCache(string options, bool stable)
    {
        Assert.Equal(stable, SmbStorageProof.IsStable(Share with { SuperOptions = options }));
    }

    [Theory]
    [InlineData(0, 30)]
    [InlineData(1, 31)]
    [InlineData(1000, 31)]
    [InlineData(1001, 32)]
    [InlineData(63009, 94)]
    [InlineData(150000, 180)]
    [InlineData(int.MaxValue, 180)]
    public void SmbOwnershipBudgetScalesWithReferencesButRemainsBounded(int references, int seconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(seconds), OrphanReferenceIndex.SmbInspectionBudget(references));
    }

    [Fact]
    public void LocalInventoryKeepsFixedBudgetAndCancellationIsNotSwallowed()
    {
        var inventory = new Torrentarr.Core.Models.TorrentInventory();
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        for (var i = 0; i < 1001; i++) inventory.LocalPathReferences[Path.Combine(root, i.ToString())] = [];
        var index = new OrphanReferenceIndex(inventory, default, allowSmb: true);
        Assert.Equal(TimeSpan.FromSeconds(30), index.InspectionBudget);
        Assert.Throws<OperationCanceledException>(() => new OrphanReferenceIndex(inventory, new CancellationToken(canceled: true), allowSmb: true));
    }

    [Fact]
    public void BudgetAndKnownIdentityFailuresAreSpecificWhileUnknownErrorsRemainGeneric()
    {
        var limit = TimeSpan.FromSeconds(94);
        Assert.Equal("Physical file-reference inspection reached its 94-second budget; complete file references were not verified.",
            OrphanReferenceIndex.InspectionBlocker(new IOException("Physical file-reference inspection reached its budget."), limit));
        Assert.Equal("Filesystem did not provide complete stable identity.",
            OrphanReferenceIndex.InspectionBlocker(new IOException("Filesystem did not provide complete stable identity."), limit));
        Assert.Null(OrphanReferenceIndex.InspectionBlocker(new IOException("Unrecognized filesystem exception."), limit));
        Assert.Equal("SMB mount changed during reference verification.",
            OrphanReferenceIndex.InspectionBlocker(new IOException("SMB mount changed during reference verification."), limit));
    }

    [Fact]
    public void MissingRecycleDestinationRequiresStableParentAndAbsentExactOrCaseAlias()
    {
        Assert.Equal("parent", SmbStorageProof.ConfirmAbsentChild("destination", () => "parent", () => ["unrelated"]));
        Assert.Throws<IOException>(() => SmbStorageProof.ConfirmAbsentChild("destination", () => "parent", () => ["Destination"]));
        var reads = 0;
        Assert.Throws<IOException>(() => SmbStorageProof.ConfirmAbsentChild("destination", () => (++reads).ToString(), () => []));
        var listings = 0;
        Assert.Throws<IOException>(() => SmbStorageProof.ConfirmAbsentChild("destination", () => "parent", () => ++listings == 1 ? [] : ["destination"]));
    }

    [Fact]
    public void OrphanCandidateRequiresPositiveSingleLinkProofAndSameFilesystem()
    {
        SmbStorageProof.RequireCandidate(directory: false, 1, sameDevice: true);
        Assert.Throws<IOException>(() => SmbStorageProof.RequireCandidate(directory: false, 0, sameDevice: true));
        Assert.Throws<IOException>(() => SmbStorageProof.RequireCandidate(directory: false, 2, sameDevice: true));
        Assert.Throws<IOException>(() => SmbStorageProof.RequireCandidate(directory: false, 1, sameDevice: false));
        SmbStorageProof.RequireCandidate(directory: true, 2, sameDevice: true);
    }

    [Theory]
    [InlineData("/", false)]
    [InlineData("/mnt", false)]
    [InlineData("/mnt/share", true)]
    [InlineData("/mnt/share/season/episode", true)]
    [InlineData("/mnt/share-other/season", false)]
    public void ExactPathProofCoversShareAndAllDescendantComponents(string path, bool required)
    {
        Assert.Equal(required, SmbStorageProof.Contains("/mnt/share", path));
    }

    [Fact]
    public void MountLookupUsesLongestUniqueMatchRegardlessOfInputOrder()
    {
        var duplicateRoot = Root with { Id = "2" };
        Assert.Equal(Share, SmbStorageProof.FindMount("/share/file", [Root, duplicateRoot, Share]));
        Assert.Equal(Share, SmbStorageProof.FindMount("/share/file", [Share, duplicateRoot, Root]));
        var duplicateShare = Share with { Id = "8" };
        Assert.Null(SmbStorageProof.FindMount("/share/file", [Share, Root, duplicateShare]));
        Assert.Equal(Root, SmbStorageProof.FindMount("/share-other/file", [Share, Root]));
        Assert.Null(SmbStorageProof.FindMount("/elsewhere/file", [Share]));
    }

    [Fact]
    public void MountInfoParsingRetainsIdentityAndEscapingWithOptionalFields()
    {
        const string line = @"7 1 0:42 /root\040name /share\011name rw shared:3 master:2 - cifs //fixture/share\134name rw,serverino,cache=strict";
        Assert.Equal(new FreeSpaceService.LinuxStorageMount("7", "0:42", "/root name", "/share\tname", "cifs",
            "rw,serverino,cache=strict", @"//fixture/share\name"), FreeSpaceService.ParseLinuxStorageMount(line));
        Assert.Equal(Root with { Source = "/dev/root" }, FreeSpaceService.ParseLinuxStorageMount("1 0 8:1 / / rw - ext4 /dev/root rw"));
        Assert.Null(FreeSpaceService.ParseLinuxStorageMount("1 0 8:1 / / rw ext4 /dev/root rw"));
        Assert.Null(FreeSpaceService.ParseLinuxStorageMount("1 0 8:1 / / rw - ext4 /dev/root"));
        Assert.Null(FreeSpaceService.ParseLinuxStorageMount("1 0 8:1 /"));
    }

    [Fact]
    public void OnlySingleUnambiguousShareWithoutNestedMountsCanAuthorizeOrphans()
    {
        Assert.Equal(Share, SmbStorageProof.RequireSingleShare("/share/sub/file", [Root, Share]));
        Assert.Throws<IOException>(() => SmbStorageProof.RequireSingleShare("/share-other/file", [Root, Share]));
        Assert.Throws<IOException>(() => SmbStorageProof.RequireSingleShare("/share/sub/file", [Root, Share, Share with { Id = "8", MountPoint = "/second" }]));
        Assert.Throws<IOException>(() => SmbStorageProof.RequireSingleShare("/share/sub/file", [Root, Share, Root with { Id = "8", MountPoint = "/share/elsewhere" }]));
        Assert.Throws<IOException>(() => SmbStorageProof.RequireSingleShare("/share/sub/file", [Root, Share, Root with { Id = "8", MountPoint = "/share" }]));
    }
}
