using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;
using WinDuo.Core.Services;

namespace WinDuo.Integrations.Controllers;

public sealed record Xbox360ControllerSpec(
    string InstanceName,
    int WindowsSessionId,
    string VirtualProfile,
    ushort VendorId,
    ushort ProductId,
    bool RequireHidIsolation);

public sealed record ControllerLeakRiskReport(
    bool HasLeakRisk,
    IReadOnlyList<string> Findings);

/// <summary>
/// Integration contract for Xbox 360 (<c>x360</c>) virtual controller provisioning and
/// OpenStreamMultiSeat #162 leak-risk evaluation (#7).
/// </summary>
public static class Xbox360ControllerAdapter
{
    // Standard Microsoft Xbox 360 Controller USB VID/PID used by XInput/ViGEm/HIDMaestro.
    public const ushort Xbox360VendorId = 0x045E;
    public const ushort Xbox360ProductId = 0x028E;

    public static Xbox360ControllerSpec BuildSpec(InstanceName instance, int windowsSessionId, SessionProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (windowsSessionId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(windowsSessionId), "Windows session ID must be greater than zero.");
        }

        string normalized = ControllerOwnershipManager.NormalizeProfileName(profile.VirtualControllerProfile);
        return new Xbox360ControllerSpec(
            InstanceName: instance.Value,
            WindowsSessionId: windowsSessionId,
            VirtualProfile: normalized,
            VendorId: Xbox360VendorId,
            ProductId: Xbox360ProductId,
            RequireHidIsolation: profile.EnableControllerIsolation);
    }

    public static ControllerLeakRiskReport EvaluateLeakRisk(ControllerIsolationAudit audit)
    {
        ArgumentNullException.ThrowIfNull(audit);
        var findings = new List<string>();

        if (!audit.HidMaestroAvailable)
        {
            findings.Add("Per-session HID isolation backend (HIDMaestro/HidHide) is not available.");
        }

        if (audit.SteamXboxFilterInStack)
        {
            findings.Add("Steam Xbox Extended Feature Support filter driver detected in stack (V-REG-162 leak risk).");
        }

        if (audit.SteamWhitelistedInHidHide)
        {
            findings.Add("steam.exe is whitelisted in HidHide, allowing isolated controllers to leak to main-desktop Steam (V-REG-162).");
        }

        if (audit.DeferredNodeRestartDetected)
        {
            findings.Add("Deferred HID device-node restart detected; reboot or re-plug controller before assuming isolation.");
        }

        foreach (string w in audit.Warnings)
        {
            if (!string.IsNullOrWhiteSpace(w))
            {
                findings.Add(w);
            }
        }

        return new ControllerLeakRiskReport(findings.Count > 0, findings);
    }
}
