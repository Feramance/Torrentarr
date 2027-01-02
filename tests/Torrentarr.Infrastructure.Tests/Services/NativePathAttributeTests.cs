using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class NativePathAttributeTests
{
    [Fact]
    public void MissingAttributesDistinguishRegularFilesDirectoriesAndFreshExistence()
    {
        var root = Directory.CreateTempSubdirectory("tarr-attributes-");
        try
        {
            var file = Path.Combine(root.FullName, "file");
            Assert.False(NativeFileStoragePaths.TryReadAttributes(file, out _));
            Assert.False(NativeFileStoragePaths.ExistsFile(Path.Combine(root.FullName, "missing-parent", "file")));
            File.WriteAllText(file, "fixture");
            Assert.True(NativeFileStoragePaths.ExistsFile(file));
            Assert.Throws<IOException>(() => NativeFileStoragePaths.ExistsFile(root.FullName));
            File.Delete(file);
            Assert.False(NativeFileStoragePaths.ExistsFile(file));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void LinuxMissingFastPathDoesNotMistakeSymlinksOrUnavailableParentsForAbsence()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Directory.CreateTempSubdirectory("tarr-attributes-");
        var denied = Directory.CreateDirectory(Path.Combine(root.FullName, "denied"));
        var mode = File.GetUnixFileMode(denied.FullName);
        try
        {
            var file = Path.Combine(root.FullName, "file");
            File.WriteAllText(file, "fixture");
            var link = Path.Combine(root.FullName, "link");
            var broken = Path.Combine(root.FullName, "broken");
            File.CreateSymbolicLink(link, file);
            File.CreateSymbolicLink(broken, Path.Combine(root.FullName, "absent"));
            Assert.Throws<IOException>(() => NativeFileStoragePaths.ExistsFile(link));
            Assert.Throws<IOException>(() => NativeFileStoragePaths.ExistsFile(broken));
            var inaccessible = Path.Combine(denied.FullName, "file");
            File.WriteAllText(inaccessible, "fixture");
            File.SetUnixFileMode(denied.FullName, UnixFileMode.None);
            // Some test runners have elevated rights. Compare the exact existing authority's
            // result; unprivileged runners must preserve UnauthorizedAccessException.
            var original = Record.Exception(() => File.GetAttributes(inaccessible));
            if (original is UnauthorizedAccessException)
            {
                Assert.Throws<UnauthorizedAccessException>(() => NativeFileStoragePaths.TryReadAttributes(inaccessible, out _));
                Assert.Throws<UnauthorizedAccessException>(() => NativeFileStoragePaths.TryReadAttributes(Path.Combine(denied.FullName, "absent"), out _));
            }
            else
            {
                Assert.Null(original);
                Assert.True(NativeFileStoragePaths.TryReadAttributes(inaccessible, out _));
            }
        }
        finally
        {
            File.SetUnixFileMode(denied.FullName, mode);
            root.Delete(true);
        }
    }
}
