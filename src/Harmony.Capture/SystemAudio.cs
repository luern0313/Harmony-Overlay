using Harmony.Core;

namespace Harmony.Capture;

public static class SystemAudio
{
    public static IAudioSource Create() =>
        OperatingSystem.IsWindows() ? new WindowsLoopback() :
        OperatingSystem.IsMacOSVersionAtLeast(15) ? new MacLoopback() :
        throw new PlatformNotSupportedException("需要 Windows 或 macOS 15 及以上版本。");
}
