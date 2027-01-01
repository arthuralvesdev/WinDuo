using WinDuo.Core.Domain;

namespace WinDuo.Diagnostics;

public sealed class MultiRdpCheck : IDiagnosticCheck
{
    public string Id => "DOC-RDP-01";
    public string Category => "Multi-RDP";
    public string Title => "TermService & TermWrap compatibility";
    public CheckExecutionScope Scope => CheckExecutionScope.WindowsOnly;

    public Task<DiagnosticCheckResult> EvaluateAsync(DiagnosticContext context, CancellationToken cancellationToken = default)
    {
        var rdp = context.Capabilities.MultiRdp;
        if (rdp is null)
        {
            return Task.FromResult(new DiagnosticCheckResult(
                Id, Category, Title, Scope, DiagnosticSeverity.Unknown,
                "Multi-RDP / TermWrap status was not probed on this host.",
                "Run scripts/diagnose-host.ps1 as Administrator on Windows 11."));
        }

        if (!rdp.RdpEnabled)
        {
            return Task.FromResult(new DiagnosticCheckResult(
                Id, Category, Title, Scope, DiagnosticSeverity.Fail,
                "Windows Remote Desktop connections are disabled (fDenyTSConnections != 0).",
                "Enable Remote Desktop in Windows settings."));
        }

        if (rdp.TermServiceRunning == false)
        {
            return Task.FromResult(new DiagnosticCheckResult(
                Id, Category, Title, Scope, DiagnosticSeverity.Fail,
                "Windows Remote Desktop Services (TermService) is not running.",
                "Start the TermService Windows service."));
        }

        if (!rdp.TermWrapInstalled)
        {
            return Task.FromResult(new DiagnosticCheckResult(
                Id, Category, Title, Scope, DiagnosticSeverity.Fail,
                "TermWrap is not detected; Windows client SKUs restrict RDP to a single concurrent session.",
                "Run scripts/install-termwrap.ps1 (using TermWrap MIT from https://github.com/llccd/TermWrap) and re-run Doctor."));
        }

        if (rdp.SingleSessionPerUserDisabled == false)
        {
            return Task.FromResult(new DiagnosticCheckResult(
                Id, Category, Title, Scope, DiagnosticSeverity.Fail,
                "fSingleSessionPerUser is enabled (1), which restricts concurrent RDP sessions.",
                "Set fSingleSessionPerUser = 0 using scripts/install-termwrap.ps1 and re-run Doctor."));
        }

        if (rdp.TermServiceRunning is null)
        {
            return Task.FromResult(new DiagnosticCheckResult(
                Id, Category, Title, Scope, DiagnosticSeverity.Unknown,
                "Remote Desktop is enabled and TermWrap is configured, but TermService status could not be queried from SCM.",
                "Run 'Get-Service TermService' or 'scripts/diagnose-host.ps1' as Administrator on Windows 11."));
        }

        if (rdp.TermWrapOffsetMatched is null)
        {
            return Task.FromResult(new DiagnosticCheckResult(
                Id, Category, Title, Scope, DiagnosticSeverity.Unknown,
                "TermWrap ServiceDll is configured, but live offset match was not found in the Application Event Log.",
                "Inspect the Windows Application Event Log for TermWrap offset finder entries or run scripts/install-termwrap.ps1 -VerifyOnly."));
        }

        if (!rdp.TermWrapOffsetMatched.Value)
        {
            return Task.FromResult(new DiagnosticCheckResult(
                Id, Category, Title, Scope, DiagnosticSeverity.Warning,
                "TermWrap is installed, but offset match failed for this Windows build (likely after a Windows Update).",
                "Update TermWrap with scripts/install-termwrap.ps1 or restore original TermService via scripts/rollback-termwrap.ps1."));
        }

        if (rdp.SingleSessionPerUserDisabled is null)
        {
            return Task.FromResult(new DiagnosticCheckResult(
                Id, Category, Title, Scope, DiagnosticSeverity.Unknown,
                "TermService is running and TermWrap offset is matched, but fSingleSessionPerUser could not be read.",
                "Inspect HKLM\\SYSTEM\\CurrentControlSet\\Control\\Terminal Server\\fSingleSessionPerUser."));
        }

        return Task.FromResult(new DiagnosticCheckResult(
            Id, Category, Title, Scope, DiagnosticSeverity.Pass,
            "TermService is running, fSingleSessionPerUser is disabled (0), and TermWrap offset is matched."));
    }
}

public sealed class GpuTopologyCheck : IDiagnosticCheck
{
    public string Id => "DOC-GPU-01";
    public string Category => "GPU";
    public string Title => "GPU detection, PCIe topology & hardware encoder";
    public CheckExecutionScope Scope => CheckExecutionScope.WindowsOnly;

    public Task<DiagnosticCheckResult> EvaluateAsync(DiagnosticContext context, CancellationToken cancellationToken = default)
    {
        var gpus = context.Capabilities.Gpus;
        if (gpus is null)
        {
            return Task.FromResult(new DiagnosticCheckResult(
                Id, Category, Title, Scope, DiagnosticSeverity.Unknown,
                "GPU PCIe topology and hardware encoder information could not be probed on this host.",
                "Run scripts/diagnose-host.ps1 on Windows 11 to inspect GPUs and PCI location."));
        }

        if (gpus.Count == 0)
        {
            return Task.FromResult(new DiagnosticCheckResult(
                Id, Category, Title, Scope, DiagnosticSeverity.Fail,
                "No GPU adapters reported in host snapshot.",
                "Verify WHQL GPU drivers are installed on Windows 11."));
        }

        var details = gpus.Select(g =>
            $"{g.Name} ({g.Vendor}) PCIe {g.PciBus:X2}:{g.PciDevice:X2}.{g.PciFunction} | VRAM {g.DedicatedVideoMemoryMb} MB | HWENC={g.SupportsHardwareEncoding} | Integrated={g.IsIntegrated}")
            .ToList();

        var encoders = gpus.Where(g => g.SupportsHardwareEncoding).ToList();
        if (encoders.Count == 0)
        {
            return Task.FromResult(new DiagnosticCheckResult(
                Id, Category, Title, Scope, DiagnosticSeverity.Fail,
                "No GPU with hardware video encoding (NVENC/AMF/QuickSync) detected.",
                "A hardware encoder is required for low-latency multi-session Sunshine streaming.",
                details));
        }

        bool hasDiscrete = encoders.Any(g => !g.IsIntegrated);
        if (!hasDiscrete)
        {
            return Task.FromResult(new DiagnosticCheckResult(
                Id, Category, Title, Scope, DiagnosticSeverity.Warning,
                "Only integrated GPU hardware encoder detected; multi-session gaming performance may be limited.",
                Details: details));
        }

        return Task.FromResult(new DiagnosticCheckResult(
            Id, Category, Title, Scope, DiagnosticSeverity.Pass,
            $"Detected {gpus.Count} GPU(s) including {encoders.Count} hardware-encoding adapter(s).",
            Details: details));
    }
}

public sealed class DisplayHostCheck : IDiagnosticCheck
{
    public string Id => "DOC-DSP-01";
    public string Category => "Display";
    public string Title => "Host display topology & SDR baseline";
    public CheckExecutionScope Scope => CheckExecutionScope.WindowsOnly;

    public Task<DiagnosticCheckResult> EvaluateAsync(DiagnosticContext context, CancellationToken cancellationToken = default)
    {
        var displays = context.Capabilities.Displays;
        if (displays is null)
        {
            return Task.FromResult(new DiagnosticCheckResult(
                Id, Category, Title, Scope, DiagnosticSeverity.Unknown,
                "Host display topology could not be probed via DisplayConfig on this host.",
                "Run scripts/diagnose-host.ps1 on Windows 11 to inspect monitors and scaling."));
        }

        if (displays.Count == 0)
        {
            return Task.FromResult(new DiagnosticCheckResult(
                Id, Category, Title, Scope, DiagnosticSeverity.Warning,
                "No active displays reported in host snapshot.",
                "Ensure a physical or virtual display is attached for session capture."));
        }

        var details = displays.Select(d =>
            $"{d.DeviceName}: {d.Width}x{d.Height}@{d.RefreshRateHz}Hz DPI={d.DpiScalePercent}% Virtual={d.IsVirtualDisplay} HDR={d.HdrEnabled}")
            .ToList();

        bool anyHdr = displays.Any(d => d.HdrEnabled);
        if (anyHdr)
        {
            return Task.FromResult(new DiagnosticCheckResult(
                Id, Category, Title, Scope, DiagnosticSeverity.Warning,
                "HDR is enabled on one or more host displays; WinDuo PoC targets SDR as its initial baseline.",
                "Test with SDR first during W2 validation before experimenting with HDR.",
                details));
        }

        return Task.FromResult(new DiagnosticCheckResult(
            Id, Category, Title, Scope, DiagnosticSeverity.Pass,
            $"Detected {displays.Count} SDR display(s).",
            Details: details));
    }
}

public sealed class AudioCapabilitiesCheck : IDiagnosticCheck
{
    public string Id => "DOC-AUD-01";
    public string Category => "Audio";
    public string Title => "Audio endpoints for per-session isolation";
    public CheckExecutionScope Scope => CheckExecutionScope.WindowsOnly;

    public Task<DiagnosticCheckResult> EvaluateAsync(DiagnosticContext context, CancellationToken cancellationToken = default)
    {
        var endpoints = context.Capabilities.AudioEndpoints;
        if (endpoints is null)
        {
            return Task.FromResult(new DiagnosticCheckResult(
                Id, Category, Title, Scope, DiagnosticSeverity.Unknown,
                "CoreAudio endpoints could not be probed on this host.",
                "Run scripts/diagnose-host.ps1 on Windows 11 to list audio devices."));
        }

        int outputs = endpoints.Count(e => !e.IsCapture);
        int inputs = endpoints.Count(e => e.IsCapture);

        if (outputs == 0)
        {
            return Task.FromResult(new DiagnosticCheckResult(
                Id, Category, Title, Scope, DiagnosticSeverity.Warning,
                "No audio playback endpoints detected; remote sessions may have no audio output.",
                "Ensure Windows Audio service is running and SlimFreeRDP audio redirection is enabled."));
        }

        return Task.FromResult(new DiagnosticCheckResult(
            Id, Category, Title, Scope, DiagnosticSeverity.Pass,
            $"Detected {outputs} playback and {inputs} capture audio endpoint(s)."));
    }
}

public sealed class DependenciesCheck : IDiagnosticCheck
{
    public string Id => "DOC-DEP-01";
    public string Category => "Dependencies";
    public string Title => "External dependencies (Sunshine GPL-3.0, SlimFreeRDP Apache-2.0)";
    public CheckExecutionScope Scope => CheckExecutionScope.WindowsOnly;

    public async Task<DiagnosticCheckResult> EvaluateAsync(DiagnosticContext context, CancellationToken cancellationToken = default)
    {
        bool hasSunshine = await context.Probe.FileExistsAsync(context.SunshineExecutablePath, cancellationToken);
        bool hasSlimRdp = await context.Probe.FileExistsAsync(context.SlimFreeRdpExecutablePath, cancellationToken);

        var missing = new List<string>();
        if (!hasSunshine)
        {
            missing.Add($"Sunshine (GPL-3.0) not found at '{context.SunshineExecutablePath}'");
        }

        if (!hasSlimRdp)
        {
            missing.Add($"SlimFreeRDP (Apache-2.0) not found at '{context.SlimFreeRdpExecutablePath}'");
        }

        if (missing.Count > 0)
        {
            return new DiagnosticCheckResult(
                Id, Category, Title, Scope, DiagnosticSeverity.Fail,
                $"Missing {missing.Count} required external dependency binary/binaries.",
                "Run scripts/install-dependencies.ps1 for official upstream download instructions.",
                missing);
        }

        return new DiagnosticCheckResult(
            Id, Category, Title, Scope, DiagnosticSeverity.Pass,
            "Required external binaries (Sunshine, SlimFreeRDP) found.");
    }
}

public sealed class UacAndLockPolicyCheck : IDiagnosticCheck
{
    public string Id => "DOC-UAC-01";
    public string Category => "Security";
    public string Title => "UAC & lock-screen policy advisory (#101)";
    public CheckExecutionScope Scope => CheckExecutionScope.WindowsOnly;

    public Task<DiagnosticCheckResult> EvaluateAsync(DiagnosticContext context, CancellationToken cancellationToken = default)
    {
        var uac = context.Capabilities.UacPolicy;
        if (uac is null)
        {
            return Task.FromResult(new DiagnosticCheckResult(
                Id, Category, Title, Scope, DiagnosticSeverity.Unknown,
                "UAC and lock-screen registry policies could not be read on this host.",
                "Run scripts/diagnose-host.ps1 on Windows 11 to inspect HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Policies\\System."));
        }

        var notes = new List<string>
        {
            $"EnableLUA (UAC): {uac.UacEnabled}",
            $"ConsentPromptBehaviorAdmin: {uac.ConsentPromptBehaviorAdmin}",
            $"PromptOnSecureDesktop: {uac.PromptOnSecureDesktop}",
            $"DisableLockWorkstation: {uac.DisableLockWorkstationPolicy}"
        };

        if (uac.DisableLockWorkstationPolicy)
        {
            return Task.FromResult(new DiagnosticCheckResult(
                Id, Category, Title, Scope, DiagnosticSeverity.Warning,
                "DisableLockWorkstation policy is enabled (observed alongside lock-screen anomalies in #101).",
                "Informational only: WinDuo does not modify Windows security policies or bypass UAC.",
                notes));
        }

        return Task.FromResult(new DiagnosticCheckResult(
            Id, Category, Title, Scope, DiagnosticSeverity.Pass,
            "UAC and lock-screen policies inspected; WinDuo respects Secure Desktop and UIPI boundaries (#101).",
            Details: notes));
    }
}
