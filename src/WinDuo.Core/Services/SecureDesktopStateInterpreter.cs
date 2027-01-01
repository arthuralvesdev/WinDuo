using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;

namespace WinDuo.Core.Services;

/// <summary>
/// Raw Windows signals gathered by a session desktop probe for pure, OS-independent interpretation.
/// </summary>
public sealed record RawDesktopProbeSignals(
    int WindowsSessionId,
    bool SessionConnected,
    bool? SessionLockedFlag,
    bool? ConsentUiActive,
    string? InputDesktopName,
    bool InputDesktopAccessDenied = false,
    string? DiagnosticNote = null);

/// <summary>
/// Pure, OS-independent interpreter that maps WTS session lock flags, UAC <c>consent.exe</c>
/// presence, and <c>OpenInputDesktop</c>/<c>GetUserObjectInformationW</c> desktop names into
/// <see cref="SecureDesktopObservation"/> and <see cref="DesktopAccessState"/> (#5, #101).
/// </summary>
public static class SecureDesktopStateInterpreter
{
    public static SecureDesktopObservation Interpret(RawDesktopProbeSignals signals)
    {
        ArgumentNullException.ThrowIfNull(signals);

        if (!signals.SessionConnected)
        {
            return new SecureDesktopObservation(
                signals.WindowsSessionId,
                SecureDesktopProbeStatus.Available,
                SecureDesktopKind.Disconnected,
                signals.InputDesktopName,
                signals.SessionLockedFlag,
                signals.ConsentUiActive,
                signals.DiagnosticNote ?? "WTS session is not active/connected.");
        }

        // 1. UAC Secure Desktop: consent.exe active in target session takes precedence.
        if (signals.ConsentUiActive == true)
        {
            return new SecureDesktopObservation(
                signals.WindowsSessionId,
                SecureDesktopProbeStatus.Available,
                SecureDesktopKind.SecureDesktopUac,
                signals.InputDesktopName ?? "Winlogon",
                signals.SessionLockedFlag,
                ConsentUiActive: true,
                DiagnosticNote: signals.DiagnosticNote ?? "UAC consent.exe detected in target session (Secure Desktop active).");
        }

        // 2. WTS explicit session lock flag (WTS_SESSIONSTATE_LOCK).
        if (signals.SessionLockedFlag == true)
        {
            return new SecureDesktopObservation(
                signals.WindowsSessionId,
                SecureDesktopProbeStatus.Available,
                SecureDesktopKind.Locked,
                signals.InputDesktopName,
                SessionLockedFlag: true,
                ConsentUiActive: signals.ConsentUiActive,
                DiagnosticNote: signals.DiagnosticNote ?? "WTS session reports locked state (WTS_SESSIONSTATE_LOCK).");
        }

        // 3. Input desktop name from OpenInputDesktop + GetUserObjectInformationW(UOI_NAME).
        if (!string.IsNullOrWhiteSpace(signals.InputDesktopName))
        {
            if (string.Equals(signals.InputDesktopName, "Winlogon", StringComparison.OrdinalIgnoreCase))
            {
                // When SessionLockedFlag is explicitly false but input desktop is Winlogon,
                // Windows switched to Secure Desktop (UAC or Ctrl+Alt+Del).
                var kind = signals.SessionLockedFlag == false
                    ? SecureDesktopKind.SecureDesktopUac
                    : SecureDesktopKind.Locked;

                return new SecureDesktopObservation(
                    signals.WindowsSessionId,
                    SecureDesktopProbeStatus.Available,
                    kind,
                    signals.InputDesktopName,
                    signals.SessionLockedFlag,
                    signals.ConsentUiActive,
                    signals.DiagnosticNote ?? $"Input desktop is '{signals.InputDesktopName}'.");
            }

            if (string.Equals(signals.InputDesktopName, "Disconnect", StringComparison.OrdinalIgnoreCase))
            {
                return new SecureDesktopObservation(
                    signals.WindowsSessionId,
                    SecureDesktopProbeStatus.Available,
                    SecureDesktopKind.Disconnected,
                    signals.InputDesktopName,
                    signals.SessionLockedFlag,
                    signals.ConsentUiActive,
                    signals.DiagnosticNote ?? "Input desktop is 'Disconnect'.");
            }

            if (string.Equals(signals.InputDesktopName, "Default", StringComparison.OrdinalIgnoreCase))
            {
                return new SecureDesktopObservation(
                    signals.WindowsSessionId,
                    SecureDesktopProbeStatus.Available,
                    SecureDesktopKind.DefaultDesktop,
                    signals.InputDesktopName,
                    signals.SessionLockedFlag,
                    signals.ConsentUiActive,
                    signals.DiagnosticNote);
            }
        }

        // 4. OpenInputDesktop failed with ERROR_ACCESS_DENIED (typical when secure desktop is active from non-SYSTEM context).
        if (signals.InputDesktopAccessDenied)
        {
            return new SecureDesktopObservation(
                signals.WindowsSessionId,
                SecureDesktopProbeStatus.Available,
                SecureDesktopKind.AccessDenied,
                signals.InputDesktopName,
                signals.SessionLockedFlag,
                signals.ConsentUiActive,
                signals.DiagnosticNote ?? "OpenInputDesktop returned ERROR_ACCESS_DENIED.");
        }

        // 5. Connected and explicitly unlocked with no consent.exe.
        if (signals.SessionLockedFlag == false)
        {
            return new SecureDesktopObservation(
                signals.WindowsSessionId,
                SecureDesktopProbeStatus.Available,
                SecureDesktopKind.DefaultDesktop,
                signals.InputDesktopName,
                SessionLockedFlag: false,
                ConsentUiActive: signals.ConsentUiActive,
                DiagnosticNote: signals.DiagnosticNote);
        }

        return new SecureDesktopObservation(
            signals.WindowsSessionId,
            SecureDesktopProbeStatus.Unavailable,
            SecureDesktopKind.Unknown,
            signals.InputDesktopName,
            signals.SessionLockedFlag,
            signals.ConsentUiActive,
            signals.DiagnosticNote ?? "Could not determine desktop lock/secure-desktop state beyond WTS connect state.");
    }

    /// <summary>
    /// Refines a coarse WTS <see cref="DesktopAccessState"/> using a <see cref="SecureDesktopObservation"/>.
    /// Never invents a transition when the probe is unavailable or unimplemented.
    /// </summary>
    public static DesktopAccessState CombineWithWtsAccess(
        DesktopAccessState wtsAccess,
        SecureDesktopObservation? observation)
    {
        if (wtsAccess == DesktopAccessState.Disconnected)
        {
            return DesktopAccessState.Disconnected;
        }

        if (observation is null || observation.Status != SecureDesktopProbeStatus.Available)
        {
            return wtsAccess;
        }

        return observation.Kind switch
        {
            SecureDesktopKind.DefaultDesktop => DesktopAccessState.Accessible,
            SecureDesktopKind.Locked => DesktopAccessState.Locked,
            SecureDesktopKind.SecureDesktopUac => DesktopAccessState.SecureDesktopUac,
            SecureDesktopKind.AccessDenied => DesktopAccessState.AccessDenied,
            SecureDesktopKind.Disconnected => DesktopAccessState.Disconnected,
            _ => wtsAccess
        };
    }
}
