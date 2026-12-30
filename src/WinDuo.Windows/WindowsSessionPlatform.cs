using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;
using WinDuo.Windows.Native;

namespace WinDuo.Windows;

/// <summary>
/// Windows Terminal Services (WTS) implementation of <see cref="ISessionPlatform"/>.
/// Executable only on Windows 11; compiled on Linux for CI verification only ([W]/[V]).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsSessionPlatform(TimeSpan? sessionWaitTimeout = null) : ISessionPlatform
{
    private readonly TimeSpan _sessionWaitTimeout = sessionWaitTimeout ?? TimeSpan.FromSeconds(20);

    public bool IsSupportedOnCurrentOs => OperatingSystem.IsWindows();

    public async Task<WindowsSessionHandle> EnsureSessionAsync(
        SessionLaunchRequest request,
        CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        var deadline = DateTimeOffset.UtcNow + _sessionWaitTimeout;

        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryFindSessionByAccount(request.Profile.WindowsAccountName, out int sessionId, out var state))
            {
                var access = MapConnectState(state);
                string profilePath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "..",
                    request.Profile.WindowsAccountName);

                return new WindowsSessionHandle(
                    WindowsSessionId: sessionId,
                    AccountName: request.Profile.WindowsAccountName,
                    ProfilePath: Path.GetFullPath(profilePath),
                    DesktopAccess: access,
                    AgentIntegrity: SessionIntegrityLevel.SystemService);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
        }

        throw new TimeoutException(
            $"Windows WTS session for '{request.Profile.WindowsAccountName}' did not appear within {_sessionWaitTimeout.TotalSeconds:0}s.");
    }

    public Task<DesktopAccessState> QueryDesktopAccessAsync(int windowsSessionId, CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        if (!WindowsNativeMethods.WTSQuerySessionInformationW(
                IntPtr.Zero,
                windowsSessionId,
                WindowsNativeMethods.WtsConnectState,
                out IntPtr buffer,
                out _))
        {
            return Task.FromResult(DesktopAccessState.Disconnected);
        }

        try
        {
            var connectState = (WindowsNativeMethods.WtsConnectStateClass)Marshal.ReadInt32(buffer);
            return Task.FromResult(MapConnectState(connectState));
        }
        finally
        {
            WindowsNativeMethods.WTSFreeMemory(buffer);
        }
    }

    public Task<int> QueryDpiScaleAsync(int windowsSessionId, CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        // Per-session DPI inspection via HKU\<SID> requires resolving the session's user SID on Windows 11 ([V]).
        // Returns baseline 100% until validated on Windows 11 with a live WTS session.
        _ = windowsSessionId;
        return Task.FromResult(100);
    }

    public Task NormalizeDpiAsync(int windowsSessionId, int targetDpiScalePercent, CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        ArgumentOutOfRangeException.ThrowIfLessThan(targetDpiScalePercent, 100);
        // SlimFreeRDP passes /scale-desktop:100 on connect; runtime DPI override via DisplayConfig/registry is [V].
        _ = windowsSessionId;
        return Task.CompletedTask;
    }

    public Task LogoffSessionAsync(int windowsSessionId, CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        if (!WindowsNativeMethods.WTSLogoffSession(IntPtr.Zero, windowsSessionId, wait: true))
        {
            int err = Marshal.GetLastWin32Error();
            // ERROR_CTX_WINSTATION_NOT_FOUND (7022) means already logged off.
            if (err != 7022)
            {
                throw new Win32Exception(err, $"WTSLogoffSession failed for session {windowsSessionId}.");
            }
        }

        return Task.CompletedTask;
    }

    private static bool TryFindSessionByAccount(
        string accountName,
        out int sessionId,
        out WindowsNativeMethods.WtsConnectStateClass connectState)
    {
        sessionId = -1;
        connectState = WindowsNativeMethods.WtsConnectStateClass.Disconnected;

        if (!WindowsNativeMethods.WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out IntPtr ptr, out int count))
        {
            return false;
        }

        try
        {
            int structSize = Marshal.SizeOf<WindowsNativeMethods.WtsSessionInfo>();
            for (int i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<WindowsNativeMethods.WtsSessionInfo>(ptr + (i * structSize));
                if (info.SessionId == 0)
                {
                    continue;
                }

                string? user = QuerySessionUserName(info.SessionId);
                if (string.Equals(user, accountName, StringComparison.OrdinalIgnoreCase))
                {
                    sessionId = info.SessionId;
                    connectState = info.State;
                    return true;
                }
            }

            return false;
        }
        finally
        {
            WindowsNativeMethods.WTSFreeMemory(ptr);
        }
    }

    private static string? QuerySessionUserName(int sessionId)
    {
        if (!WindowsNativeMethods.WTSQuerySessionInformationW(
                IntPtr.Zero,
                sessionId,
                WindowsNativeMethods.WtsUserName,
                out IntPtr buffer,
                out _))
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUni(buffer);
        }
        finally
        {
            WindowsNativeMethods.WTSFreeMemory(buffer);
        }
    }

    private static DesktopAccessState MapConnectState(WindowsNativeMethods.WtsConnectStateClass state) =>
        state switch
        {
            WindowsNativeMethods.WtsConnectStateClass.Active => DesktopAccessState.Accessible,
            WindowsNativeMethods.WtsConnectStateClass.Connected => DesktopAccessState.Accessible,
            WindowsNativeMethods.WtsConnectStateClass.Disconnected => DesktopAccessState.Disconnected,
            _ => DesktopAccessState.Disconnected
        };

    private static void EnsureWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("WindowsSessionPlatform requires Windows 11.");
        }
    }
}
