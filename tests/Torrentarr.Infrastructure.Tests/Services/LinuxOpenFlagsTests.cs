using System.Runtime.InteropServices;
using FluentAssertions;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class LinuxOpenFlagsTests
{
    [Theory]
    [InlineData(Architecture.X64, 1 << 16, 1 << 17)]
    [InlineData(Architecture.Arm64, 1 << 14, 1 << 15)]
    [InlineData(Architecture.Arm, 1 << 14, 1 << 15)]
    public void DirectoryAndNoFollowFlagsMatchLinuxAbi(Architecture architecture, int directoryOnly, int noFollow)
    {
        var flags = LinuxOpenFlags.ForArchitecture(architecture);

        flags.DirectoryOnly.Should().Be(directoryOnly);
        flags.NoFollow.Should().Be(noFollow);
    }
}
