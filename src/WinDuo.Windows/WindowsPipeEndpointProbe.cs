using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using WinDuo.Core.Ipc;
using WinDuo.Windows.Native;

namespace WinDuo.Windows;

/// <summary>
/// Probes Windows named-pipe existence via <c>WaitNamedPipeW</c> so the CLI can distinguish
/// a provably absent service (<c>ERROR_FILE_NOT_FOUND</c>) from access denied
/// (<c>ERROR_ACCESS_DENIED</c>) or a busy/unresponsive service (<c>ERROR_SEM_TIMEOUT</c> /
/// <c>ERROR_PIPE_BUSY</c>).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsPipeEndpointProbe : IPipeEndpointProbe
{
    private const int ErrorFileNotFound = 2;
    private const int ErrorAccessDenied = 5;
    private const int ErrorSemTimeout = 121;
    private const int ErrorPipeBusy = 231;

    public PipeEndpointState Probe(string pipeName)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("WindowsPipeEndpointProbe requires Windows 11.");
        }

        if (string.IsNullOrWhiteSpace(pipeName))
        {
            return PipeEndpointState.NotFound;
        }

        string fullPath = $@"\\.\pipe\{pipeName}";
        if (WindowsNativeMethods.WaitNamedPipeW(fullPath, 1))
        {
            return PipeEndpointState.Exists;
        }

        int err = Marshal.GetLastWin32Error();
        return err switch
        {
            ErrorFileNotFound => PipeEndpointState.NotFound,
            ErrorAccessDenied => PipeEndpointState.AccessDenied,
            ErrorSemTimeout or ErrorPipeBusy => PipeEndpointState.Exists,
            _ => PipeEndpointState.Unknown
        };
    }
}
