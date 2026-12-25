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

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
