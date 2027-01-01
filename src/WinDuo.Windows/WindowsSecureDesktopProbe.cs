using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using WinDuo.Core.Abstractions;
using WinDuo.Core.Services;
using WinDuo.Windows.Native;

namespace WinDuo.Windows;

/// <summary>
/// Windows 11 implementation of <see cref="ISecureDesktopProbe"/> (#5, #101).
/// Inspects WTS session lock state (<c>WTSSessionInfoEx</c> <c>SessionFlags</c>), read-only presence of
/// <c>consent.exe</c> inside the target session, and (when executing inside the same session)
/// <c>OpenInputDesktop</c> + <c>GetUserObjectInformationW(UOI_NAME)</c>. Never bypasses UAC.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsSecureDesktopProbe : ISecureDesktopProbe
{
    public Task<SecureDesktopObservation> ProbeSessionAsync(
        int windowsSessionId,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("WindowsSecureDesktopProbe requires Windows 11.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (!TryQueryConnectState(windowsSessionId, out var connectState))
        {
            return Task.FromResult(new SecureDesktopObservation(
                windowsSessionId,
                SecureDesktopProbeStatus.Available,
                SecureDesktopKind.Disconnected,
                DiagnosticNote: $"WTS session {windowsSessionId} could not be queried."));
        }

        bool connected = connectState is WindowsNativeMethods.WtsConnectStateClass.Active
            or WindowsNativeMethods.WtsConnectStateClass.Connected;

        bool? sessionLockedFlag = TryQueryWtsSessionLockedFlag(windowsSessionId);
        bool? consentUiActive = TryDetectConsentProcessInSession(windowsSessionId);

        string? inputDesktopName = null;
        bool inputDesktopAccessDenied = false;

        // OpenInputDesktop only applies to the calling process's own window station/session.
        if (TryGetCurrentProcessSessionId(out int currentSessionId) && currentSessionId == windowsSessionId)
        {
            (inputDesktopName, inputDesktopAccessDenied) = TryQueryCurrentInputDesktopName();
        }

        var signals = new RawDesktopProbeSignals(
            WindowsSessionId: windowsSessionId,
            SessionConnected: connected,
            SessionLockedFlag: sessionLockedFlag,
            ConsentUiActive: consentUiActive,
            InputDesktopName: inputDesktopName,
            InputDesktopAccessDenied: inputDesktopAccessDenied);

        return Task.FromResult(SecureDesktopStateInterpreter.Interpret(signals));
    }

    private static bool TryQueryConnectState(int sessionId, out WindowsNativeMethods.WtsConnectStateClass connectState)
    {
        connectState = WindowsNativeMethods.WtsConnectStateClass.Disconnected;
        if (!WindowsNativeMethods.WTSQuerySessionInformationW(
                IntPtr.Zero,
                sessionId,
                WindowsNativeMethods.WtsConnectState,
                out IntPtr buffer,
                out _))
        {
            return false;
        }

        try
        {
            connectState = (WindowsNativeMethods.WtsConnectStateClass)Marshal.ReadInt32(buffer);
            return true;
        }
        finally
        {
            WindowsNativeMethods.WTSFreeMemory(buffer);
        }
    }

    /// <summary>
    /// Reads <c>WTSINFOEX_LEVEL1_W.SessionFlags</c> from <c>WTSQuerySessionInformationW(WTSSessionInfoEx)</c>.
    /// Layout: Level (DWORD, offset 0), SessionId (DWORD, offset 4), SessionState (DWORD, offset 8),
    /// SessionFlags (LONG, offset 12). On Windows 8+/10/11: 0 = locked, 1 = unlocked.
    /// </summary>
    private static bool? TryQueryWtsSessionLockedFlag(int sessionId)
    {
        if (!WindowsNativeMethods.WTSQuerySessionInformationW(
                IntPtr.Zero,
                sessionId,
                WindowsNativeMethods.WtsSessionInfoEx,
                out IntPtr buffer,
                out int bytesReturned))
        {
            return null;
        }

        try
        {
            if (bytesReturned < 16)
            {
                return null;
            }

            int level = Marshal.ReadInt32(buffer, 0);
            if (level != 1)
            {
                return null;
            }

            int sessionFlags = Marshal.ReadInt32(buffer, 12);
            return sessionFlags switch
            {
                WindowsNativeMethods.WtsSessionStateLock => true,
                WindowsNativeMethods.WtsSessionStateUnlock => false,
                _ => null
            };
        }
        finally
        {
            WindowsNativeMethods.WTSFreeMemory(buffer);
        }
    }

    private static bool? TryDetectConsentProcessInSession(int sessionId)
    {
        try
        {
            var processes = Process.GetProcessesByName("consent");
            try
            {
                foreach (var proc in processes)
                {
                    if (WindowsNativeMethods.ProcessIdToSessionId(unchecked((uint)proc.Id), out uint procSessionId) &&
                        procSessionId == unchecked((uint)sessionId))
                    {
                        return true;
                    }
                }

                return false;
            }
            finally
            {
                foreach (var proc in processes)
                {
                    proc.Dispose();
                }
            }
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static bool TryGetCurrentProcessSessionId(out int sessionId)
    {
        if (WindowsNativeMethods.ProcessIdToSessionId(unchecked((uint)Environment.ProcessId), out uint sid))
        {
            sessionId = checked((int)sid);
            return true;
        }

        sessionId = -1;
        return false;
    }

    private static (string? DesktopName, bool AccessDenied) TryQueryCurrentInputDesktopName()
    {
        IntPtr hDesktop = WindowsNativeMethods.OpenInputDesktop(0, fInherit: false, WindowsNativeMethods.DesktopReadObjects);
        if (hDesktop == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            return (null, err == WindowsNativeMethods.ErrorAccessDenied);
        }

        try
        {
            _ = WindowsNativeMethods.GetUserObjectInformationW(hDesktop, WindowsNativeMethods.UoiName, IntPtr.Zero, 0, out uint needed);
            if (needed == 0 || needed > 4096)
            {
                return (null, false);
            }

            IntPtr buffer = Marshal.AllocHGlobal(checked((int)needed));
            try
            {
                if (!WindowsNativeMethods.GetUserObjectInformationW(hDesktop, WindowsNativeMethods.UoiName, buffer, needed, out _))
                {
                    return (null, false);
                }

                return (Marshal.PtrToStringUni(buffer), false);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            WindowsNativeMethods.CloseDesktop(hDesktop);
        }
    }
}
