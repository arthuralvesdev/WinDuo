using WinDuo.Core.Domain;

namespace WinDuo.Core.Services;

public enum DesktopAccessAction
{
    Proceed = 0,
    WaitForUnlockAndRetryCapture = 1,
    PauseCaptureDuringSecureDesktop = 2,
    FlagIntegrityBoundaryWarning = 3,
    ReconnectRdpSession = 4
}

public sealed record DesktopAccessDecision(
    DesktopAccessAction Action,
    bool ShouldFreezeSession,
    string Guidance);

/// <summary>
/// Regression safeguard for OpenStreamMultiSeat #101 (elevated apps freezing isolated seats and
/// E_ACCESSDENIED on DuplicateOutput when restarting a locked session).
/// Never bypasses Windows UAC or security boundaries; instead handles desktop transitions gracefully.
/// </summary>
public static class UacAndLockPolicyGuard
{
    public static DesktopAccessDecision Evaluate(
        DesktopAccessState desktopAccess,
        SessionIntegrityLevel agentIntegrity,
        bool elevatedWindowDetected = false)
    {
        if (desktopAccess == DesktopAccessState.SecureDesktopUac)
        {
            return new DesktopAccessDecision(
                Action: DesktopAccessAction.PauseCaptureDuringSecureDesktop,
                ShouldFreezeSession: false,
                Guidance: "Windows Secure Desktop (UAC) is active. Capture is paused cleanly without bypassing UAC; resume automatically once the user responds.");
        }

        if (desktopAccess is DesktopAccessState.Locked or DesktopAccessState.AccessDenied)
        {
            return new DesktopAccessDecision(
                Action: DesktopAccessAction.WaitForUnlockAndRetryCapture,
                ShouldFreezeSession: false,
                Guidance: "Session desktop is locked or DuplicateOutput returned E_ACCESSDENIED (#101). Hold capture restart until session unlock completes rather than entering a black-screen loop.");
        }

        if (desktopAccess == DesktopAccessState.Disconnected)
        {
            return new DesktopAccessDecision(
                Action: DesktopAccessAction.ReconnectRdpSession,
                ShouldFreezeSession: false,
                Guidance: "RDP session is disconnected. Re-establish headless SlimFreeRDP connection before starting Sunshine capture.");
        }

        if (elevatedWindowDetected && agentIntegrity == SessionIntegrityLevel.MediumUser)
        {
            return new DesktopAccessDecision(
                Action: DesktopAccessAction.FlagIntegrityBoundaryWarning,
                ShouldFreezeSession: false,
                Guidance: "UIPI boundary detected (#101): medium-integrity user agent cannot inject input into elevated windows. Run the WinDuo service supervisor with appropriate SYSTEM/session boundaries or run the target app non-elevated.");
        }

        return new DesktopAccessDecision(
            Action: DesktopAccessAction.Proceed,
            ShouldFreezeSession: false,
            Guidance: "Desktop is accessible and integrity boundaries are healthy.");
    }
}
