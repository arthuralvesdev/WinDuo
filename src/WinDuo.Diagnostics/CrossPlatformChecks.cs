using WinDuo.Core.Domain;
using WinDuo.Core.Services;

namespace WinDuo.Diagnostics;

public sealed class RuntimeEnvironmentCheck : IDiagnosticCheck
{
    public string Id => "DOC-ENV-01";
    public string Category => "Environment";
    public string Title => "Runtime & CPU topology";
    public CheckExecutionScope Scope => CheckExecutionScope.CrossPlatform;

    public Task<DiagnosticCheckResult> EvaluateAsync(DiagnosticContext context, CancellationToken cancellationToken = default)
    {
        var caps = context.Capabilities;
        var details = new List<string>
        {
            $"OS: {caps.OperatingSystem} ({caps.OsVersion})",
            $"Logical processors: {caps.LogicalProcessorCount}",
            $"Elevated process: {caps.IsElevated}"
        };

        if (!caps.IsWindows)
        {
            return Task.FromResult(new DiagnosticCheckResult(
                Id, Category, Title, Scope, DiagnosticSeverity.Info,
                $"Running on non-Windows host ({caps.OperatingSystem}); Windows-only checks will be skipped.",
                "Run WinDuo Doctor on a Windows 11 host for full hardware, RDP, and GPU validation.",
                details));
        }

        if (caps.LogicalProcessorCount < 6)
        {
            return Task.FromResult(new DiagnosticCheckResult(
                Id, Category, Title, Scope, DiagnosticSeverity.Warning,
                $"Only {caps.LogicalProcessorCount} logical processors detected; 6+ cores recommended for concurrent gaming sessions.",
                "Consider limiting concurrent instances to 1 or pinning CPU affinity per seat.",
                details));
        }

        return Task.FromResult(new DiagnosticCheckResult(
            Id, Category, Title, Scope, DiagnosticSeverity.Pass,
            $"Windows host with {caps.LogicalProcessorCount} logical processors.",
            Details: details));
    }
}

public sealed class ConfigurationValidityCheck : IDiagnosticCheck
{
    public string Id => "DOC-CFG-01";
    public string Category => "Configuration";
    public string Title => "Configuration & winduo-* profile validation";
    public CheckExecutionScope Scope => CheckExecutionScope.CrossPlatform;

    public Task<DiagnosticCheckResult> EvaluateAsync(DiagnosticContext context, CancellationToken cancellationToken = default)
    {
        var cfg = context.Configuration;
        var errors = new List<string>();
        var warnings = new List<string>();

        if (cfg.BaseSunshinePort is < 1029 or > 60000)
        {
            errors.Add($"BaseSunshinePort {cfg.BaseSunshinePort} is outside safe range 1029..60000.");
        }

        if (cfg.PortBlockStride < PortAllocator.HighestOffset - PortAllocator.LowestOffset + 1)
        {
            errors.Add($"PortBlockStride {cfg.PortBlockStride} is too small and causes Sunshine port overlaps.");
        }

        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in cfg.Profiles)
        {
            if (!InstanceName.TryParse(profile.Name, out _, out string err))
            {
                errors.Add(err);
            }
            else if (!seenNames.Add(profile.Name))
            {
                errors.Add($"Duplicate profile name '{profile.Name}'.");
            }

            if (profile.Display.ColorMode != ColorMode.Sdr)
            {
                warnings.Add($"Profile '{profile.Name}' uses {profile.Display.ColorMode}; SDR is the recommended baseline.");
            }
        }

        if (errors.Count > 0)
        {
            return Task.FromResult(new DiagnosticCheckResult(
                Id, Category, Title, Scope, DiagnosticSeverity.Fail,
                $"Configuration has {errors.Count} validation error(s).",
                "Fix the invalid settings in winduo.json before starting sessions.",
                errors));
        }

        if (warnings.Count > 0)
        {
            return Task.FromResult(new DiagnosticCheckResult(
                Id, Category, Title, Scope, DiagnosticSeverity.Warning,
                $"Configuration valid with {warnings.Count} warning(s) across {cfg.Profiles.Count} profile(s).",
                Details: warnings));
        }

        return Task.FromResult(new DiagnosticCheckResult(
            Id, Category, Title, Scope, DiagnosticSeverity.Pass,
            $"Configuration valid ({cfg.Profiles.Count} profile(s), base port {cfg.BaseSunshinePort}, stride {cfg.PortBlockStride})."));
    }
}

public sealed class PortAvailabilityCheck : IDiagnosticCheck
{
    public string Id => "DOC-NET-01";
    public string Category => "Network";
    public string Title => "Isolated loopback & Sunshine port availability";
    public CheckExecutionScope Scope => CheckExecutionScope.CrossPlatform;

    public async Task<DiagnosticCheckResult> EvaluateAsync(DiagnosticContext context, CancellationToken cancellationToken = default)
    {
        var cfg = context.Configuration;
        var allocator = new PortAllocator(cfg.BaseSunshinePort, cfg.PortBlockStride, cfg.RdpPort);
        var busy = new List<string>();
        int checkedCount = 0;

        var profilesToCheck = cfg.Profiles.Count > 0
            ? cfg.Profiles.Select(p => InstanceName.TryParse(p.Name, out var n, out _) ? n : InstanceName.Parse("winduo-seat1")).Take(4)
            : [InstanceName.Parse("winduo-seat1")];

        foreach (var instance in profilesToCheck)
        {
            var alloc = allocator.Allocate(instance);
            int[] ports =
            [
                alloc.SunshineHttpsPort,
                alloc.SunshineBasePort,
                alloc.SunshineWebUiPort,
                alloc.SunshineVideoPort,
                alloc.SunshineControlPort,
                alloc.SunshineAudioPort,
                alloc.SunshineRtspPort
            ];

            foreach (int port in ports)
            {
                checkedCount++;
                if (!await context.Probe.IsPortAvailableAsync(alloc.LoopbackAddress, port, cancellationToken))
                {
                    busy.Add($"{alloc.LoopbackAddress}:{port} ({instance.Value})");
                }
            }
        }

        if (busy.Count > 0)
        {
            return new DiagnosticCheckResult(
                Id, Category, Title, Scope, DiagnosticSeverity.Fail,
                $"{busy.Count} of {checkedCount} required port(s) are unavailable.",
                "Stop conflicting services or adjust BaseSunshinePort / PortBlockStride in winduo.json.",
                busy);
        }

        return new DiagnosticCheckResult(
            Id, Category, Title, Scope, DiagnosticSeverity.Pass,
            $"All {checkedCount} checked loopback/Sunshine port(s) are available.");
    }
}

public sealed class DpiPolicyCheck : IDiagnosticCheck
{
    public string Id => "DOC-DPI-01";
    public string Category => "Display";
    public string Title => "DPI scaling policy (#154 safeguard)";
    public CheckExecutionScope Scope => CheckExecutionScope.CrossPlatform;

    public Task<DiagnosticCheckResult> EvaluateAsync(DiagnosticContext context, CancellationToken cancellationToken = default)
    {
        var risky = new List<string>();

        foreach (var profile in context.Configuration.Profiles)
        {
            var eval = DpiNormalizationPolicy.Evaluate(profile, profile.Display.DpiScalePercent);
            if (eval.HighRiskForBlackScreen)
            {
                risky.Add($"Profile '{profile.Name}': {eval.Reason}");
            }
        }

        if (context.Capabilities.Displays is not null)
        {
            foreach (var display in context.Capabilities.Displays)
            {
                if (display.DpiScalePercent >= 150)
                {
                    risky.Add($"Host display '{display.DeviceName}' is at {display.DpiScalePercent}% scaling (risk of #154 black screen).");
                }
            }
        }

        if (risky.Count > 0)
        {
            return Task.FromResult(new DiagnosticCheckResult(
                Id, Category, Title, Scope, DiagnosticSeverity.Warning,
                $"Detected {risky.Count} DPI scaling risk(s) related to issue #154.",
                "Enable NormalizeDpiOnStart = true and use 100% scaling as the SDR baseline.",
                risky));
        }

        if (context.Capabilities.IsWindows && context.Capabilities.Displays is null)
        {
            return Task.FromResult(new DiagnosticCheckResult(
                Id, Category, Title, Scope, DiagnosticSeverity.Unknown,
                "Configured profiles comply with 100% DPI, but live Windows host display DPI was not probed.",
                "Run scripts/diagnose-host.ps1 on Windows 11 to inspect live display scaling."));
        }

        return Task.FromResult(new DiagnosticCheckResult(
            Id, Category, Title, Scope, DiagnosticSeverity.Pass,
            "All configured profiles and observed displays comply with the 100% DPI baseline (#154)."));
    }
}

/// <summary>
/// Strictly informational and defensive AntiCheatGuard check.
/// Never bypasses, disables, or interferes with any anti-cheat system or Windows protection.
/// </summary>
public sealed class AntiCheatGuardCheck : IDiagnosticCheck
{
    public string Id => "DOC-ACG-01";
    public string Category => "AntiCheatGuard";
    public string Title => "Anti-cheat compatibility advisory (informational only)";
    public CheckExecutionScope Scope => CheckExecutionScope.CrossPlatform;

    public Task<DiagnosticCheckResult> EvaluateAsync(DiagnosticContext context, CancellationToken cancellationToken = default)
    {
        if (context.Capabilities.AntiCheatComponents is null)
        {
            return Task.FromResult(new DiagnosticCheckResult(
                Id, Category, Title, Scope,
                context.Capabilities.IsWindows ? DiagnosticSeverity.Unknown : DiagnosticSeverity.Info,
                context.Capabilities.IsWindows
                    ? "Anti-cheat service inventory was not probed on this host (informational only)."
                    : "Informational AntiCheatGuard active; Windows service inspection requires a Windows 11 host.",
                context.Capabilities.IsWindows ? "Run scripts/diagnose-host.ps1 on Windows 11 to inspect installed anti-cheat services." : null));
        }

        var detected = context.Capabilities.AntiCheatComponents.Where(c => c.Detected).ToList();
        if (detected.Count > 0)
        {
            var details = detected
                .Select(c => $"{c.Name} ({c.ServiceOrDriverName}): {c.AdvisoryNote}")
                .ToList();

            return Task.FromResult(new DiagnosticCheckResult(
                Id, Category, Title, Scope, DiagnosticSeverity.Warning,
                $"Detected {detected.Count} anti-cheat component(s). Kernel anti-cheat software may block multi-session or virtualized play.",
                "Informational only: WinDuo does NOT bypass or modify anti-cheat systems. Run protected titles on the primary console session only.",
                details));
        }

        return Task.FromResult(new DiagnosticCheckResult(
            Id, Category, Title, Scope, DiagnosticSeverity.Info,
            context.Capabilities.IsWindows
                ? "No known conflicting anti-cheat services detected in host snapshot (informational only)."
                : "Informational AntiCheatGuard active; Windows service inspection requires a Windows 11 host."));
    }
}
