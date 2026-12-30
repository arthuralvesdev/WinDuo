using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using WinDuo.Core.Ipc;
using WinDuo.Windows.Native;

namespace WinDuo.Windows;

/// <summary>
/// Creates Windows named pipe server instances via <c>CreateNamedPipeW</c> with:
/// <list type="bullet">
/// <item><description>Protected DACL (<c>D:P(A;;GA;;;SY)(A;;GA;;;BA)</c>) granting access only to <c>SYSTEM</c> (<c>S-1-5-18</c>) and <c>Administrators</c> (<c>S-1-5-32-544</c>) by SID.</description></item>
/// <item><description><c>PIPE_REJECT_REMOTE_CLIENTS</c> so remote SMB clients are rejected by the Windows kernel.</description></item>
/// <item><description><c>FILE_FLAG_FIRST_PIPE_INSTANCE</c> on the initial instance so WinDuo detects another process squatting on the pipe name.</description></item>
/// </list>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsPipeServerFactory : INamedPipeServerFactory
{
    private const uint PipeAccessDuplexOverlapped = 0x00000003 | 0x40000000;
    private const uint FileFlagFirstPipeInstance = 0x00080000;
    private const uint PipeTypeByteRejectRemote = 0x00000000 | 0x00000008;
    private const uint PipeUnlimitedInstances = 255;
    private const uint BufferSize = 65536;
    private const int ErrorAccessDenied = 5;

    public NamedPipeServerStream CreateServerStream(string pipeName, int maxServerInstances, bool isFirstInstance = false)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("WindowsPipeServerFactory requires Windows 11.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);

        if (!WindowsNativeMethods.ConvertStringSecurityDescriptorToSecurityDescriptorW(
                WinDuoIpcConstants.PipeDirectorySddl,
                WindowsNativeMethods.SddlRevision1,
                out IntPtr sd,
                out _))
        {
            throw new Win32Exception(
                Marshal.GetLastWin32Error(),
                "Failed to build SYSTEM/Administrators-only security descriptor for WinDuo control pipe.");
        }

        try
        {
            var secAttr = new WindowsNativeMethods.SecurityAttributes
            {
                Length = Marshal.SizeOf<WindowsNativeMethods.SecurityAttributes>(),
                SecurityDescriptor = sd,
                InheritHandle = false
            };

            uint openMode = PipeAccessDuplexOverlapped | (isFirstInstance ? FileFlagFirstPipeInstance : 0);
            uint instances = maxServerInstances <= 0 || maxServerInstances > 255
                ? PipeUnlimitedInstances
                : checked((uint)maxServerInstances);

            string fullPipePath = $@"\\.\pipe\{pipeName}";
            IntPtr handle = WindowsNativeMethods.CreateNamedPipeW(
                fullPipePath,
                openMode,
                PipeTypeByteRejectRemote,
                instances,
                BufferSize,
                BufferSize,
                0,
                ref secAttr);

            if (handle == new IntPtr(-1) || handle == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                if (isFirstInstance && err == ErrorAccessDenied)
                {
                    throw new InvalidOperationException(
                        $"Named pipe '{fullPipePath}' already exists (created by another process); refusing to attach.");
                }

                throw new Win32Exception(err, $"CreateNamedPipeW failed for '{fullPipePath}'.");
            }

            var safeHandle = new SafePipeHandle(handle, ownsHandle: true);
            return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, safeHandle);
        }
        finally
        {
            WindowsNativeMethods.LocalFree(sd);
        }
    }
}
