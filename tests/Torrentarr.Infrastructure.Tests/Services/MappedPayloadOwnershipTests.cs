using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class MappedPayloadOwnershipTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "torrentarr-ownership-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void MissingAliasedEntryStillProtectsStagedSource()
    {
        var first = Directory.CreateDirectory(Path.Combine(_root, "first")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(_root, "second")).FullName;
        var source = Path.Combine(first, "payload");
        var alias = Path.Combine(second, "payload");
        File.WriteAllText(source, "fixture");

        // Distinct mapped names, same physical directory identity. Unlike a symlink,
        // a real bind alias can pass path validation; this seam supplies native IDs.
        var ownership = new MappedPayloadOwnership([source], default,
            (_, directory) => directory ? "parent-object" : "file-object");
        Assert.True(ownership.SourceIsUnchanged(source));
        File.Move(source, Path.Combine(_root, "stage"));
        Assert.True(ownership.HasOtherOwner([alias]));
        Assert.False(ownership.HasOtherOwner([Path.Combine(second, "different")]));
    }

    [Fact]
    public void UnverifiedFilesystemCannotProveOtherMappedOwnershipIndependent()
    {
        var first = Directory.CreateDirectory(Path.Combine(_root, "first")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(_root, "second")).FullName;
        var source = Path.Combine(first, "payload");
        var alias = Path.Combine(second, "different");
        File.WriteAllText(source, "fixture");
        File.WriteAllText(alias, "fixture");
        var ownership = new MappedPayloadOwnership([source], default,
            (path, directory) => path.StartsWith(second, StringComparison.Ordinal) ? null : directory ? "parent" : "object");

        Assert.Null(ownership.HasOtherOwner([alias]));
        Assert.True(ownership.HasOtherOwner([source]));
        Assert.False(ownership.HasOtherOwner([]));
    }

    [Fact]
    public void UnverifiedIndependenceStillRequiresEachOriginalSourceIdentity()
    {
        Directory.CreateDirectory(_root);
        var first = Path.Combine(_root, "first");
        var second = Path.Combine(_root, "second");
        File.WriteAllText(first, "data");
        File.WriteAllText(second, "data");
        var originalTime = File.GetLastWriteTimeUtc(second);
        var ownership = new MappedPayloadOwnership([first, second], default, (_, _) => null);

        Assert.True(ownership.AllSourcesCaptured);
        Assert.False(ownership.HasOtherOwner([]));
        Assert.True(ownership.SourceIsUnchanged(first));
        Assert.True(ownership.SourceIsUnchanged(second));
        File.Move(second, Path.Combine(_root, "original"));
        File.WriteAllText(second, "swap");
        File.SetLastWriteTimeUtc(second, originalTime);
        Assert.True(ownership.SourceIsUnchanged(first));
        Assert.False(ownership.SourceIsUnchanged(second));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("missing-unverified")]
    [InlineData("length")]
    [InlineData("mtime")]
    public void SourceMetadataChangeOrInitiallyMissingFileCannotAuthorizeMove(string scenario)
    {
        Directory.CreateDirectory(_root);
        var source = Path.Combine(_root, "payload");
        var missing = scenario.StartsWith("missing", StringComparison.Ordinal);
        if (!missing) File.WriteAllText(source, "data");
        var ownership = new MappedPayloadOwnership([source], default, scenario == "missing-unverified" ? (_, _) => null : null);
        Assert.Equal(!missing, ownership.AllSourcesCaptured);
        if (!missing) Assert.True(ownership.SourceIsUnchanged(source));
        if (scenario == "mtime") File.SetLastWriteTimeUtc(source, File.GetLastWriteTimeUtc(source).AddMinutes(-1));
        else File.WriteAllText(source, "more data");
        Assert.False(ownership.SourceIsUnchanged(source));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
