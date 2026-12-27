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
    public void OnlySingleUnambiguousShareWithoutNestedMountsCanAuthorizeOrphans()
    {
        Assert.Equal(Share, SmbStorageProof.RequireSingleShare("/share/sub/file", [Root, Share]));
        Assert.Throws<IOException>(() => SmbStorageProof.RequireSingleShare("/share-other/file", [Root, Share]));
        Assert.Throws<IOException>(() => SmbStorageProof.RequireSingleShare("/share/sub/file", [Root, Share, Share with { Id = "8", MountPoint = "/second" }]));
        Assert.Throws<IOException>(() => SmbStorageProof.RequireSingleShare("/share/sub/file", [Root, Share, Root with { Id = "8", MountPoint = "/share/elsewhere" }]));
        Assert.Throws<IOException>(() => SmbStorageProof.RequireSingleShare("/share/sub/file", [Root, Share, Root with { Id = "8", MountPoint = "/share" }]));
    }
}
