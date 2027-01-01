using WinDuo.Core.Domain;

namespace WinDuo.Core.Services;

public sealed record MultiRdpPreflightDecision(
    bool Allowed,
    string Message,
    string? Warning = null);

/// <summary>
/// Pre-start safety policy (#15) that blocks <c>winduo start</c> with a clear message whenever
/// concurrent RDP sessions are not available, preventing WinDuo from disconnecting the primary
/// Windows console user.
/// </summary>
public static class MultiRdpPreflightPolicy
{
    public static MultiRdpPreflightDecision Evaluate(MultiRdpStatus? status)
    {
        if (status is null)
        {
            return new MultiRdpPreflightDecision(
                Allowed: false,
                Message: "Cannot verify Multi-RDP / TermWrap status; blocking session start to avoid disconnecting the primary Windows user. Run 'winduo doctor' or 'scripts/install-termwrap.ps1 -VerifyOnly'.");
        }

        if (!status.RdpEnabled)
        {
            return new MultiRdpPreflightDecision(
                Allowed: false,
                Message: "Windows Remote Desktop is disabled (fDenyTSConnections != 0); blocking session start. Enable Remote Desktop or run 'scripts/install-termwrap.ps1'.");
        }

        if (status.TermServiceRunning == false)
        {
            return new MultiRdpPreflightDecision(
                Allowed: false,
                Message: "Windows Remote Desktop Services (TermService) is not running; blocking session start. Start TermService and retry.");
        }

        if (status.TermServiceRunning is null)
        {
            return new MultiRdpPreflightDecision(
                Allowed: false,
                Message: "Could not verify TermService status from Service Control Manager; blocking session start to protect the primary console session.");
        }

        if (!status.TermWrapInstalled)
        {
            return new MultiRdpPreflightDecision(
                Allowed: false,
                Message: "TermWrap is not installed; starting an RDP session on Windows Home/Pro would disconnect the primary user. Run 'scripts/install-termwrap.ps1' first.");
        }

        if (status.SingleSessionPerUserDisabled == false)
        {
            return new MultiRdpPreflightDecision(
                Allowed: false,
                Message: "fSingleSessionPerUser is enabled (1), which blocks concurrent RDP sessions; run 'scripts/install-termwrap.ps1' to set fSingleSessionPerUser = 0.");
        }

        if (status.TermWrapOffsetMatched == false)
        {
            return new MultiRdpPreflightDecision(
                Allowed: false,
                Message: "TermWrap offset does not match the current Windows build (likely after a Windows Update); blocking session start to avoid disconnecting the primary user. Update TermWrap or run 'scripts/rollback-termwrap.ps1'.");
        }

        var warnings = new List<string>();
        if (status.TermWrapOffsetMatched is null)
        {
            warnings.Add("TermWrap is configured, but live Event Log offset match could not be confirmed yet; check Application Event Log after Windows Updates.");
        }

        if (status.SingleSessionPerUserDisabled is null)
        {
            warnings.Add("fSingleSessionPerUser registry value could not be read; verify concurrent session policy with 'winduo doctor'.");
        }

        return new MultiRdpPreflightDecision(
            Allowed: true,
            Message: "Multi-RDP prerequisites verified.",
            Warning: warnings.Count > 0 ? string.Join(" ", warnings) : null);
    }
}
