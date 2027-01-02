using Torrentarr.Core.Services;
using Xunit;

namespace Torrentarr.Core.Tests.Services;

public sealed class NativeClientPathTests
{
    [Theory]
    [InlineData("/", "/")]
    [InlineData("/share//folder/", "/share//folder")]
    [InlineData(@"/share/a\b/", @"/share/a\b")]
    [InlineData(@"C:\", "C:/")]
    [InlineData(@"C:\data\file\", "C:/data/file")]
    [InlineData(@"\\Server\Share\file\", "//Server/Share/file")]
    [InlineData("//Server/Share/", "//Server/Share")]
    [InlineData("//Server", null)]
    [InlineData("//Server//file", null)]
    [InlineData("///Share/file", null)]
    [InlineData("//?/C:/file", null)]
    [InlineData(@"//Server\Share/file", null)]
    [InlineData("/a/./b", null)]
    [InlineData("/a/../b", null)]
    [InlineData("/a/..file/", "/a/..file")]
    [InlineData("/a/\0b", null)]
    public void AbsoluteNormalizationRetainsNativePathRules(string path, string? expected)
    {
        Assert.Equal(expected != null, NativeClientPath.TryNormalize(path, out var normalized));
        Assert.Equal(expected ?? "", normalized);
    }

    [Theory]
    [InlineData("a/b", false, "a/b")]
    [InlineData(@"a\b", false, @"a\b")]
    [InlineData(@"a\b", true, "a/b")]
    [InlineData("a//b", false, null)]
    [InlineData("a/", false, null)]
    [InlineData(@"a\", true, null)]
    [InlineData("a/./b", false, null)]
    [InlineData("a/../b", false, null)]
    [InlineData("a/..file", false, "a/..file")]
    [InlineData("a/b:c", false, "a/b:c")]
    [InlineData("a/b:c", true, null)]
    public void RelativeNormalizationPreservesEmptySegmentAndTraversalRules(string path, bool windows, string? expected)
    {
        Assert.Equal(expected != null, NativeClientPath.TryNormalizeRelative(path, windows, out var normalized));
        Assert.Equal(expected ?? "", normalized);
    }

    [Theory]
    [InlineData("/folder/file", "/", true)]
    [InlineData("/folder/file", "/folder/", true)]
    [InlineData("/folder-other/file", "/folder", false)]
    [InlineData("/Folder/file", "/folder", false)]
    [InlineData(@"/folder\other/file", "/folder", false)]
    [InlineData(@"C:\Folder\file", "c:/folder/", true)]
    [InlineData(@"C:\Folder\file", "c:/", true)]
    [InlineData(@"\\Server\Share\file", "//server/share/", true)]
    [InlineData(@"\\Server\Share-other\file", "//server/share", false)]
    [InlineData(@"//Server\Share/file", "//server/share", false)]
    [InlineData("/a/../b", "/", false)]
    public void PrefixMatchesOnlyNativeSegmentBoundaries(string path, string prefix, bool matches)
        => Assert.Equal(matches, NativeClientPath.MatchesPrefix(path, prefix));
}
