using System.Runtime.InteropServices;

namespace Torrentarr.Infrastructure.Services;

internal static class LinuxOpenFlags
{
    internal static readonly (int DirectoryOnly, int NoFollow) Current = ForArchitecture(RuntimeInformation.ProcessArchitecture);

    internal static (int DirectoryOnly, int NoFollow) ForArchitecture(Architecture architecture)
    {
        // Linux's ARM and ARM64 ABIs retain distinct directory and no-follow flags.
        return architecture is Architecture.Arm or Architecture.Arm64
            ? (1 << 14, 1 << 15)
            : (1 << 16, 1 << 17);
    }
}
