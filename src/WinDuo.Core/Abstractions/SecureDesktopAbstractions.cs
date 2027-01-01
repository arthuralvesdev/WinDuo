using WinDuo.Core.Domain;

namespace WinDuo.Core.Abstractions;

public enum SecureDesktopProbeStatus
{
    Available = 0,
    NotImplemented = 1,
    Unavailable = 2
}

public enum SecureDesktopKind
{
    DefaultDesktop = 0,
    Locked = 1,
    SecureDesktopUac = 2,
    Disconnected = 3,
    AccessDenied = 4,
    Unknown = 5
}

public sealed record SecureDesktopObservation(
    int WindowsSessionId,
    SecureDesktopProbeStatus Status,
    SecureDesktopKind Kind,
    string? DesktopName = null,
    bool? SessionLockedFlag = null,
    bool? ConsentUiActive = null,
    string? DiagnosticNote = null);

/// <summary>
/// Probes the real desktop state of a Windows session beyond WTS connect state, detecting
/// lock screens (<c>WTS_SESSIONSTATE_LOCK</c> / <c>Winlogon</c> desktop) and UAC Secure Desktop
/// (<c>consent.exe</c> / <c>OpenInputDesktop</c>) without ever bypassing UAC (#5, #101).
/// </summary>
public interface ISecureDesktopProbe
{
    Task<SecureDesktopObservation> ProbeSessionAsync(
        int windowsSessionId,
        CancellationToken cancellationToken = default);
}
