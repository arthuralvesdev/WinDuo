using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;
using WinDuo.Diagnostics;
using Xunit;

namespace WinDuo.Diagnostics.Tests;

public sealed class DoctorTests
{
    private sealed class StubHostProbe(
        HostCapabilities capabilities,
        Func<string, int, bool>? portFree = null,
        Func<string, bool>? fileExists = null) : IHostProbe
    {
        public Task<HostCapabilities> ProbeAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(capabilities);

        public Task<bool> IsPortAvailableAsync(string bindAddress, int port, CancellationToken cancellationToken = default) =>
            Task.FromResult(portFree?.Invoke(bindAddress, port) ?? true);

        public Task<bool> FileExistsAsync(string path, CancellationToken cancellationToken = default) =>
            Task.FromResult(fileExists?.Invoke(path) ?? true);
    }

    private static HostCapabilities HealthyWindowsHost(IReadOnlyList<AntiCheatComponentInfo>? antiCheat = null) => new(
        OperatingSystem: "Microsoft Windows 11 Pro",
        OsVersion: "10.0.26100.0",
        IsWindows: true,
        IsElevated: true,
        LogicalProcessorCount: 16,
        Gpus:
        [
            new GpuAdapterInfo("0:1", "NVIDIA GeForce RTX 4070", "NVIDIA", 12288, 1, 0, 0, true, false)
        ],
        Displays:
        [
            new DisplayTopologyInfo("DISPLAY1", 1920, 1080, 60, 100, false, false)
        ],
        AudioEndpoints:
        [
            new AudioEndpointInfo("out-1", "Speakers", false, true),
            new AudioEndpointInfo("in-1", "Microphone", true, true)
        ],
        MultiRdp: new MultiRdpStatus(RdpEnabled: true, TermServiceRunning: true, TermWrapInstalled: true, TermWrapOffsetMatched: true, Details: "OK", SingleSessionPerUserDisabled: true),
        UacPolicy: new UacPolicyInfo(true, 5, true, false),
        AntiCheatComponents: antiCheat ?? []);

    [Fact]
    public async Task Doctor_OnRealLinuxHost_RunsCrossPlatformAndSkipsWindowsChecks()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var engine = DoctorEngine.CreateDefault();
        var report = await engine.RunAsync(
            WinDuoConfiguration.CreateDefault(),
            new CrossPlatformHostProbe(),
            "/nonexistent/sunshine.exe",
            "/nonexistent/wfreerdp.exe");

        Assert.False(report.IsWindowsHost);
        Assert.False(report.HasFailures);
        Assert.Equal(6, report.SkippedCount);
        Assert.All(report.Results.Where(r => r.Scope == CheckExecutionScope.WindowsOnly),
            r => Assert.Equal(DiagnosticSeverity.Skipped, r.Severity));
        Assert.All(report.Results.Where(r => r.Scope == CheckExecutionScope.CrossPlatform),
            r => Assert.NotEqual(DiagnosticSeverity.Skipped, r.Severity));
    }

    [Fact]
    public async Task Doctor_HealthySimulatedWindowsHost_PassesAllChecks()
    {
        var engine = DoctorEngine.CreateDefault();
        var report = await engine.RunAsync(
            WinDuoConfiguration.CreateDefault(),
            new StubHostProbe(HealthyWindowsHost()),
            @"C:\Program Files\Sunshine\sunshine.exe",
            @"C:\ProgramData\WinDuo\deps\SlimFreeRDP\wfreerdp.exe");

        Assert.True(report.IsWindowsHost);
        Assert.False(report.HasFailures);
        Assert.Equal(0, report.SkippedCount);
        Assert.Equal(0, report.WarningCount);
        Assert.Equal(11, report.Results.Count);
    }

    [Fact]
    public async Task Doctor_MissingTermWrapAndGpuEncoder_ReportsFailures()
    {
        var degraded = HealthyWindowsHost() with
        {
            MultiRdp = new MultiRdpStatus(RdpEnabled: true, TermServiceRunning: true, TermWrapInstalled: false, TermWrapOffsetMatched: false, Details: null),
            Gpus = [new GpuAdapterInfo("0:0", "Microsoft Basic Display Adapter", "Microsoft", 0, 0, 0, 0, false, true)]
        };

        var report = await DoctorEngine.CreateDefault().RunAsync(
            WinDuoConfiguration.CreateDefault(),
            new StubHostProbe(degraded, fileExists: _ => false),
            "sunshine.exe",
            "wfreerdp.exe");

        Assert.True(report.HasFailures);
        Assert.Equal(DiagnosticSeverity.Fail, report.Results.Single(r => r.Id == "DOC-RDP-01").Severity);
        Assert.Equal(DiagnosticSeverity.Fail, report.Results.Single(r => r.Id == "DOC-GPU-01").Severity);
        Assert.Equal(DiagnosticSeverity.Fail, report.Results.Single(r => r.Id == "DOC-DEP-01").Severity);
    }

    [Fact]
    public async Task Doctor_BusyPort_FailsNetworkCheck()
    {
        var report = await DoctorEngine.CreateDefault().RunAsync(
            WinDuoConfiguration.CreateDefault(),
            new StubHostProbe(HealthyWindowsHost(), portFree: (_, port) => port != 48089),
            "sunshine.exe",
            "wfreerdp.exe");

        var net = report.Results.Single(r => r.Id == "DOC-NET-01");
        Assert.Equal(DiagnosticSeverity.Fail, net.Severity);
        Assert.Contains("48089", string.Join(" ", net.Details ?? []), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Doctor_Dpi154AndUac101AndAntiCheatGuard_EmitInformationalWarnings()
    {
        var host = HealthyWindowsHost(
        [
            new AntiCheatComponentInfo("Riot Vanguard", "vgk", true, "Kernel anti-cheat detected.")
        ]) with
        {
            Displays = [new DisplayTopologyInfo("DISPLAY1", 3840, 2160, 60, 200, false, true)],
            UacPolicy = new UacPolicyInfo(true, 5, true, DisableLockWorkstationPolicy: true)
        };

        var report = await DoctorEngine.CreateDefault().RunAsync(
            WinDuoConfiguration.CreateDefault(),
            new StubHostProbe(host),
            "sunshine.exe",
            "wfreerdp.exe");

        var dpi = report.Results.Single(r => r.Id == "DOC-DPI-01");
        var uac = report.Results.Single(r => r.Id == "DOC-UAC-01");
        var acg = report.Results.Single(r => r.Id == "DOC-ACG-01");
        var dsp = report.Results.Single(r => r.Id == "DOC-DSP-01");

        Assert.Equal(DiagnosticSeverity.Warning, dpi.Severity);
        Assert.Equal(DiagnosticSeverity.Warning, uac.Severity);
        Assert.Equal(DiagnosticSeverity.Warning, acg.Severity);
        Assert.Equal(DiagnosticSeverity.Warning, dsp.Severity);
        Assert.Contains("does NOT bypass", acg.Remediation, StringComparison.Ordinal);
        Assert.Contains("does not modify", uac.Remediation, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Formatter_ProducesTextMarkdownAndJson()
    {
        var report = await DoctorEngine.CreateDefault().RunAsync(
            WinDuoConfiguration.CreateDefault(),
            new StubHostProbe(HealthyWindowsHost()),
            "sunshine.exe",
            "wfreerdp.exe");

        string text = DoctorReportFormatter.Format(report, "text");
        string md = DoctorReportFormatter.Format(report, "markdown");
        string json = DoctorReportFormatter.Format(report, "json");

        Assert.Contains("WinDuo Doctor Report", text, StringComparison.Ordinal);
        Assert.Contains("| Severity | ID |", md, StringComparison.Ordinal);
        Assert.Contains("\"DOC-ACG-01\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Doctor_WindowsHostWithUnprobedSubsystems_ReportsUnknownNeverFakePassOrFail()
    {
        var partialWindows = new HostCapabilities(
            OperatingSystem: "Microsoft Windows 11 Pro",
            OsVersion: "10.0.26100.0",
            IsWindows: true,
            IsElevated: true,
            LogicalProcessorCount: 16,
            Gpus: null,
            Displays: null,
            AudioEndpoints: null,
            MultiRdp: new MultiRdpStatus(RdpEnabled: true, TermServiceRunning: true, TermWrapInstalled: true, TermWrapOffsetMatched: null, Details: "ServiceDll=TermWrap.dll"),
            UacPolicy: null,
            AntiCheatComponents: null);

        var report = await DoctorEngine.CreateDefault().RunAsync(
            WinDuoConfiguration.CreateDefault(),
            new StubHostProbe(partialWindows),
            "sunshine.exe",
            "wfreerdp.exe");

        Assert.False(report.HasFailures);
        Assert.Equal(DiagnosticSeverity.Unknown, report.Results.Single(r => r.Id == "DOC-GPU-01").Severity);
        Assert.Equal(DiagnosticSeverity.Unknown, report.Results.Single(r => r.Id == "DOC-DSP-01").Severity);
        Assert.Equal(DiagnosticSeverity.Unknown, report.Results.Single(r => r.Id == "DOC-AUD-01").Severity);
        Assert.Equal(DiagnosticSeverity.Unknown, report.Results.Single(r => r.Id == "DOC-RDP-01").Severity);
        Assert.Equal(DiagnosticSeverity.Unknown, report.Results.Single(r => r.Id == "DOC-UAC-01").Severity);
        Assert.Equal(DiagnosticSeverity.Unknown, report.Results.Single(r => r.Id == "DOC-DPI-01").Severity);
        Assert.Equal(DiagnosticSeverity.Unknown, report.Results.Single(r => r.Id == "DOC-ACG-01").Severity);
        Assert.Equal(7, report.UnknownCount);
    }

    [Fact]
    public async Task Doctor_RdpEnabledButTermServiceStopped_FailsWithSpecificReason()
    {
        var host = HealthyWindowsHost() with
        {
            MultiRdp = new MultiRdpStatus(RdpEnabled: true, TermServiceRunning: false, TermWrapInstalled: true, TermWrapOffsetMatched: true, Details: null)
        };

        var report = await DoctorEngine.CreateDefault().RunAsync(
            WinDuoConfiguration.CreateDefault(),
            new StubHostProbe(host),
            "sunshine.exe",
            "wfreerdp.exe");

        var rdp = report.Results.Single(r => r.Id == "DOC-RDP-01");
        Assert.Equal(DiagnosticSeverity.Fail, rdp.Severity);
        Assert.Contains("TermService", rdp.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Doctor_TermServiceUnreadableFromScm_ReportsUnknown()
    {
        var host = HealthyWindowsHost() with
        {
            MultiRdp = new MultiRdpStatus(RdpEnabled: true, TermServiceRunning: null, TermWrapInstalled: true, TermWrapOffsetMatched: true, Details: null, SingleSessionPerUserDisabled: true)
        };

        var report = await DoctorEngine.CreateDefault().RunAsync(
            WinDuoConfiguration.CreateDefault(),
            new StubHostProbe(host),
            "sunshine.exe",
            "wfreerdp.exe");

        var rdp = report.Results.Single(r => r.Id == "DOC-RDP-01");
        Assert.Equal(DiagnosticSeverity.Unknown, rdp.Severity);
        Assert.Contains("SCM", rdp.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Doctor_SingleSessionPerUserEnabled_FailsRdpCheck()
    {
        var host = HealthyWindowsHost() with
        {
            MultiRdp = new MultiRdpStatus(RdpEnabled: true, TermServiceRunning: true, TermWrapInstalled: true, TermWrapOffsetMatched: true, Details: null, SingleSessionPerUserDisabled: false)
        };

        var report = await DoctorEngine.CreateDefault().RunAsync(
            WinDuoConfiguration.CreateDefault(),
            new StubHostProbe(host),
            "sunshine.exe",
            "wfreerdp.exe");

        var rdp = report.Results.Single(r => r.Id == "DOC-RDP-01");
        Assert.Equal(DiagnosticSeverity.Fail, rdp.Severity);
        Assert.Contains("fSingleSessionPerUser", rdp.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Doctor_TermWrapOffsetMismatchAfterWindowsUpdate_WarnsWithRollbackRemediation()
    {
        var host = HealthyWindowsHost() with
        {
            MultiRdp = new MultiRdpStatus(RdpEnabled: true, TermServiceRunning: true, TermWrapInstalled: true, TermWrapOffsetMatched: false, Details: null, SingleSessionPerUserDisabled: true)
        };

        var report = await DoctorEngine.CreateDefault().RunAsync(
            WinDuoConfiguration.CreateDefault(),
            new StubHostProbe(host),
            "sunshine.exe",
            "wfreerdp.exe");

        var rdp = report.Results.Single(r => r.Id == "DOC-RDP-01");
        Assert.Equal(DiagnosticSeverity.Warning, rdp.Severity);
        Assert.Contains("rollback-termwrap.ps1", rdp.Remediation, StringComparison.OrdinalIgnoreCase);
    }
}
