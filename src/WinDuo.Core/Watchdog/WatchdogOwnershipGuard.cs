using WinDuo.Core.Domain;

namespace WinDuo.Core.Watchdog;

/// <summary>
/// Hard safety boundary ensuring the watchdog NEVER terminates a process or logs off a Windows
/// session that WinDuo itself did not create and track under a valid <c>winduo-*</c> instance.
/// </summary>
public static class WatchdogOwnershipGuard
{
    public static bool IsManagedInstanceName(string? instanceName) =>
        !string.IsNullOrWhiteSpace(instanceName) && InstanceName.TryParse(instanceName, out _, out _);

    /// <summary>
    /// Returns <c>true</c> only when <paramref name="candidateProcessId"/> is a positive PID that
    /// matches either the tracked <c>StreamingHostProcessId</c> or <c>RdpClientProcessId</c> of a
    /// WinDuo-managed <c>winduo-*</c> session.
    /// </summary>
    public static bool CanTerminateProcess(SessionRuntimeInfo session, int candidateProcessId)
    {
        ArgumentNullException.ThrowIfNull(session);

        if (candidateProcessId <= 0 || !IsManagedInstanceName(session.InstanceName))
        {
            return false;
        }

        return session.StreamingHostProcessId == candidateProcessId ||
               session.RdpClientProcessId == candidateProcessId;
    }

    /// <summary>
    /// Returns <c>true</c> only when <paramref name="candidateSessionId"/> is a non-zero WTS
    /// session ID tracked by a WinDuo-managed <c>winduo-*</c> session (never session 0 or foreign sessions).
    /// </summary>
    public static bool CanLogoffSession(SessionRuntimeInfo session, int candidateSessionId)
    {
        ArgumentNullException.ThrowIfNull(session);

        if (candidateSessionId <= 0 || !IsManagedInstanceName(session.InstanceName))
        {
            return false;
        }

        return session.WindowsSessionId == candidateSessionId;
    }
}
