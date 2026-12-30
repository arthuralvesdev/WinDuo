using WinDuo.Core.Ipc;
using WinDuo.Windows;

namespace WinDuo.Service.Tests;

/// <summary>Selects the same pipe probe the CLI uses on each OS, so CI on Windows exercises the real one.</summary>
internal static class PlatformEndpointProbe
{
    public static IPipeEndpointProbe Create() =>
        OperatingSystem.IsWindows() ? new WindowsPipeEndpointProbe() : new CrossPlatformPipeEndpointProbe();
}
