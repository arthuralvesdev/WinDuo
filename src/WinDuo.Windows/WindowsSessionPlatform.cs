using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;
using WinDuo.Core.Services;
using WinDuo.Windows.Native;

namespace WinDuo.Windows;

/// <summary>
/// Windows Terminal Services (WTS) implementation of <see cref="ISessionPlatform"/>.
/// Resolves user profile paths via <c>GetUserProfileDirectoryW</c>, reads per-session DPI from
/// <c>HKU\&lt;SID&gt;\Control Panel\Desktop\WindowMetrics\AppliedDPI</c>, and normalizes DPI
/// strictly for WinDuo-managed <c>winduo-*</c> sessions via <see cref="SessionDpiNormalizer"/>
/// with mandatory read-back verification (#4). Never invents a fake 100% value when DPI cannot be read.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsSessionPlatform(
    TimeSpan? sessionWaitTimeout = null,
    ISecureDesktopProbe? secureDesktopProbe = null) : ISessionPlatform
{
    private readonly TimeSpan _sessionWaitTimeout = sessionWaitTimeout ?? TimeSpan.FromSeconds(20);
    private readonly WindowsSessionDpiBackend _dpiBackend = new();
    private readonly ISecureDesktopProbe _secureDesktopProbe = secureDesktopProbe ?? new WindowsSecureDesktopProbe();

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
                string? profilePath = TryGetUserProfileDirectory(sessionId);

                return new WindowsSessionHandle(
                    WindowsSessionId: sessionId,
                    AccountName: request.Profile.WindowsAccountName,
                    ProfilePath: profilePath,
                    DesktopAccess: access,
                    AgentIntegrity: SessionIntegrityLevel.SystemService);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
        }

        throw new TimeoutException(
            $"Windows WTS session for '{request.Profile.WindowsAccountName}' did not appear within {_sessionWaitTimeout.TotalSeconds:0}s.");
    }

    public async Task<DesktopAccessState> QueryDesktopAccessAsync(int windowsSessionId, CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        if (!WindowsNativeMethods.WTSQuerySessionInformationW(
                IntPtr.Zero,
                windowsSessionId,
                WindowsNativeMethods.WtsConnectState,
                out IntPtr buffer,
                out _))
        {
            return DesktopAccessState.Disconnected;
        }

        DesktopAccessState wtsAccess;
        try
        {
            var connectState = (WindowsNativeMethods.WtsConnectStateClass)Marshal.ReadInt32(buffer);
            wtsAccess = MapConnectState(connectState);
        }
        finally
        {
            WindowsNativeMethods.WTSFreeMemory(buffer);
        }

        if (wtsAccess == DesktopAccessState.Disconnected)
        {
            return DesktopAccessState.Disconnected;
        }

        var probeObservation = await _secureDesktopProbe.ProbeSessionAsync(windowsSessionId, cancellationToken);
        return SecureDesktopStateInterpreter.CombineWithWtsAccess(wtsAccess, probeObservation);
    }

    public Task<int?> QueryDpiScaleAsync(int windowsSessionId, CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        return Task.FromResult(QueryDpiScaleCore(windowsSessionId));
    }

    public Task<DpiNormalizationResult> NormalizeDpiAsync(int windowsSessionId, int targetDpiScalePercent, CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        var result = SessionDpiNormalizer.Normalize(_dpiBackend, windowsSessionId, targetDpiScalePercent);
        return Task.FromResult(result);
    }

    public Task LogoffSessionAsync(int windowsSessionId, CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        if (!WindowsNativeMethods.WTSLogoffSession(IntPtr.Zero, windowsSessionId, wait: true))
        {
            int err = Marshal.GetLastWin32Error();
            if (err != 7022)
            {
                throw new Win32Exception(err, $"WTSLogoffSession failed for session {windowsSessionId}.");
            }
        }

        return Task.CompletedTask;
    }

    private static string? TryGetUserProfileDirectory(int sessionId)
    {
        if (!WindowsNativeMethods.WTSQueryUserToken(sessionId, out IntPtr userToken))
        {
            return null;
        }

        try
        {
            uint size = 0;
            _ = WindowsNativeMethods.GetUserProfileDirectoryW(userToken, null, ref size);
            if (size == 0)
            {
                return null;
            }

            char[] buffer = new char[size];
            if (!WindowsNativeMethods.GetUserProfileDirectoryW(userToken, buffer, ref size))
            {
                return null;
            }

            int nullIdx = Array.IndexOf(buffer, '\0');
            return nullIdx >= 0 ? new string(buffer, 0, nullIdx) : new string(buffer);
        }
        finally
        {
            WindowsNativeMethods.CloseHandle(userToken);
        }
    }

    private static string? TryGetSessionUserSid(int sessionId)
    {
        if (!WindowsNativeMethods.WTSQueryUserToken(sessionId, out IntPtr userToken))
        {
            return null;
        }

        try
        {
            _ = WindowsNativeMethods.GetTokenInformation(userToken, WindowsNativeMethods.TokenUserInfoClass, IntPtr.Zero, 0, out int length);
            if (length <= 0)
            {
                return null;
            }

            IntPtr buffer = Marshal.AllocHGlobal(length);
            try
            {
                if (!WindowsNativeMethods.GetTokenInformation(userToken, WindowsNativeMethods.TokenUserInfoClass, buffer, length, out _))
                {
                    return null;
                }

                var user = Marshal.PtrToStructure<WindowsNativeMethods.SidAndAttributes>(buffer);
                if (!WindowsNativeMethods.ConvertSidToStringSidW(user.Sid, out IntPtr sidStrPtr))
                {
                    return null;
                }

                try
                {
                    return Marshal.PtrToStringUni(sidStrPtr);
                }
                finally
                {
                    WindowsNativeMethods.LocalFree(sidStrPtr);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            WindowsNativeMethods.CloseHandle(userToken);
        }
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

    private static int? QueryDpiScaleCore(int windowsSessionId)
    {
        string? sid = TryGetSessionUserSid(windowsSessionId);
        if (string.IsNullOrWhiteSpace(sid))
        {
            return null;
        }

        int? dpi = WindowsRegistryReader.ReadDword(
            WindowsNativeMethods.HkeyUsers,
            $@"{sid}\Control Panel\Desktop\WindowMetrics",
            "AppliedDPI")
            ?? WindowsRegistryReader.ReadDword(
                WindowsNativeMethods.HkeyUsers,
                $@"{sid}\Control Panel\Desktop",
                "LogPixels");

        if (dpi is null or <= 0)
        {
            return null;
        }

        return (int)Math.Round(dpi.Value * 100.0 / 96.0);
    }

    private sealed class WindowsSessionDpiBackend : ISessionDpiBackend
    {
        public string? QuerySessionAccountName(int windowsSessionId) =>
            QuerySessionUserName(windowsSessionId);

        public int? QuerySessionDpiPercent(int windowsSessionId) =>
            QueryDpiScaleCore(windowsSessionId);

        public bool TryApplySessionDpi(int windowsSessionId, int dpiPixels, out string? error)
        {
            string? sid = TryGetSessionUserSid(windowsSessionId);
            if (string.IsNullOrWhiteSpace(sid))
            {
                error = $"Could not resolve user SID for WTS session {windowsSessionId}.";
                return false;
            }

            string desktopKey = $@"{sid}\Control Panel\Desktop";
            string metricsKey = $@"{sid}\Control Panel\Desktop\WindowMetrics";

            if (!WindowsRegistryReader.WriteDword(WindowsNativeMethods.HkeyUsers, desktopKey, "Win8DpiScaling", 1, out int err1))
            {
                error = $"Failed to write Win8DpiScaling in HKU\\{sid} (Win32 error {err1}).";
                return false;
            }

            if (!WindowsRegistryReader.WriteDword(WindowsNativeMethods.HkeyUsers, desktopKey, "LogPixels", dpiPixels, out int err2))
            {
                error = $"Failed to write LogPixels in HKU\\{sid} (Win32 error {err2}).";
                return false;
            }

            if (!WindowsRegistryReader.WriteDword(WindowsNativeMethods.HkeyUsers, metricsKey, "AppliedDPI", dpiPixels, out int err3))
            {
                error = $"Failed to write AppliedDPI in HKU\\{sid} (Win32 error {err3}).";
                return false;
            }

            error = null;
            return true;
        }
    }

    private static void EnsureWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("WindowsSessionPlatform requires Windows 11.");
        }
    }
}
