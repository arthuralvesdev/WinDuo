using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;
using WinDuo.Core.Services;
using WinDuo.Windows.Native;

namespace WinDuo.Windows;

/// <summary>
/// Windows 11 host probe for WinDuo Doctor ([W]/[V]).
/// Probes DXGI/SetupAPI GPUs, DisplayConfig monitors, CoreAudio endpoints, Windows Event Log
/// TermWrap offset status, registry UAC/RDP policies, and informational AntiCheat service keys.
/// Any subsystem whose live read fails returns <c>null</c> so Doctor reports <c>Unknown</c>
/// rather than fabricated pass/fail results.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsHostProbe : IHostProbe
{
    private static readonly (string Product, string[] Services)[] KnownAntiCheatServices =
    [
        ("EasyAntiCheat", ["EasyAntiCheat", "EasyAntiCheat_EOS"]),
        ("BattlEye", ["BEService"]),
        ("Riot Vanguard", ["vgc", "vgk"]),
        ("FACEIT", ["FACEIT", "FACEITService"]),
        ("EA Javelin", ["EAAntiCheatService"]),
        ("nProtect GameGuard", ["GameGuard"])
    ];

    public Task<HostCapabilities> ProbeAsync(CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("WindowsHostProbe requires Windows 11.");
        }

        var gpus = HostProbeInterpreter.InterpretGpus(WindowsHardwareProbes.ProbeGpus());
        var displays = HostProbeInterpreter.InterpretDisplays(WindowsHardwareProbes.ProbeDisplays());
        var audioEndpoints = HostProbeInterpreter.InterpretAudioEndpoints(WindowsHardwareProbes.ProbeAudioEndpoints());

        var caps = new HostCapabilities(
            OperatingSystem: RuntimeInformation.OSDescription,
            OsVersion: Environment.OSVersion.Version.ToString(),
            IsWindows: true,
            IsElevated: Environment.IsPrivilegedProcess,
            LogicalProcessorCount: Environment.ProcessorCount,
            Gpus: gpus,
            Displays: displays,
            AudioEndpoints: audioEndpoints,
            MultiRdp: ProbeMultiRdp(),
            UacPolicy: ProbeUacPolicy(),
            AntiCheatComponents: ProbeAntiCheatServices());

        return Task.FromResult(caps);
    }

    public Task<bool> IsPortAvailableAsync(string bindAddress, int port, CancellationToken cancellationToken = default)
    {
        if (!IPAddress.TryParse(bindAddress, out var ip))
        {
            return Task.FromResult(false);
        }

        TcpListener? listener = null;
        try
        {
            listener = new TcpListener(ip, port);
            listener.Start();
            return Task.FromResult(true);
        }
        catch (SocketException)
        {
            return Task.FromResult(false);
        }
        finally
        {
            listener?.Stop();
        }
    }

    public Task<bool> FileExistsAsync(string path, CancellationToken cancellationToken = default) =>
        Task.FromResult(!string.IsNullOrWhiteSpace(path) && File.Exists(path));

    private static MultiRdpStatus? ProbeMultiRdp()
    {
        int? denyTs = WindowsRegistryReader.ReadDword(
            WindowsNativeMethods.HkeyLocalMachine,
            @"SYSTEM\CurrentControlSet\Control\Terminal Server",
            "fDenyTSConnections");

        int? singleSession = WindowsRegistryReader.ReadDword(
            WindowsNativeMethods.HkeyLocalMachine,
            @"SYSTEM\CurrentControlSet\Control\Terminal Server",
            "fSingleSessionPerUser");

        string? serviceDll = WindowsRegistryReader.ReadString(
            WindowsNativeMethods.HkeyLocalMachine,
            @"SYSTEM\CurrentControlSet\Services\TermService\Parameters",
            "ServiceDll");

        bool? termServiceRunning = TryQueryServiceRunning("TermService");

        if (denyTs is null && singleSession is null && serviceDll is null && termServiceRunning is null)
        {
            return null;
        }

        bool rdpEnabled = denyTs == 0;
        bool? singleSessionDisabled = singleSession is int s ? s == 0 : null;
        bool termWrapInstalled = !string.IsNullOrWhiteSpace(serviceDll) &&
            serviceDll.Contains("TermWrap", StringComparison.OrdinalIgnoreCase);

        bool? offsetMatched = termWrapInstalled
            ? HostProbeInterpreter.EvaluateTermWrapOffsetMatched(WindowsHardwareProbes.ProbeTermWrapEvents())
            : null;

        return new MultiRdpStatus(
            RdpEnabled: rdpEnabled,
            TermServiceRunning: termServiceRunning,
            TermWrapInstalled: termWrapInstalled,
            TermWrapOffsetMatched: offsetMatched,
            Details: $"ServiceDll={serviceDll ?? "<unreadable>"}, fDenyTSConnections={denyTs?.ToString(CultureInfo.InvariantCulture) ?? "<unreadable>"}, fSingleSessionPerUser={singleSession?.ToString(CultureInfo.InvariantCulture) ?? "<unreadable>"}, TermServiceRunning={termServiceRunning?.ToString() ?? "<unreadable>"}, TermWrapOffsetMatched={offsetMatched?.ToString() ?? "<unknown>"}",
            SingleSessionPerUserDisabled: singleSessionDisabled);
    }

    private static bool? TryQueryServiceRunning(string serviceName)
    {
        IntPtr scm = WindowsNativeMethods.OpenSCManagerW(null, null, WindowsNativeMethods.ScManagerConnect);
        if (scm == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            IntPtr svc = WindowsNativeMethods.OpenServiceW(scm, serviceName, WindowsNativeMethods.ServiceQueryStatus);
            if (svc == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                if (!WindowsNativeMethods.QueryServiceStatus(svc, out var status))
                {
                    return null;
                }

                return status.CurrentState == WindowsNativeMethods.ServiceRunning;
            }
            finally
            {
                _ = WindowsNativeMethods.CloseServiceHandle(svc);
            }
        }
        finally
        {
            _ = WindowsNativeMethods.CloseServiceHandle(scm);
        }
    }

    private static UacPolicyInfo? ProbeUacPolicy()
    {
        const string key = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
        int? enableLua = WindowsRegistryReader.ReadDword(WindowsNativeMethods.HkeyLocalMachine, key, "EnableLUA");
        int? consent = WindowsRegistryReader.ReadDword(WindowsNativeMethods.HkeyLocalMachine, key, "ConsentPromptBehaviorAdmin");
        int? secureDesktop = WindowsRegistryReader.ReadDword(WindowsNativeMethods.HkeyLocalMachine, key, "PromptOnSecureDesktop");
        int? disableLock = WindowsRegistryReader.ReadDword(WindowsNativeMethods.HkeyLocalMachine, key, "DisableLockWorkstation");

        if (enableLua is null && consent is null && secureDesktop is null && disableLock is null)
        {
            return null;
        }

        return new UacPolicyInfo(
            UacEnabled: (enableLua ?? 1) != 0,
            ConsentPromptBehaviorAdmin: consent ?? 5,
            PromptOnSecureDesktop: (secureDesktop ?? 1) != 0,
            DisableLockWorkstationPolicy: (disableLock ?? 0) != 0);
    }

    private static List<AntiCheatComponentInfo> ProbeAntiCheatServices()
    {
        var results = new List<AntiCheatComponentInfo>(KnownAntiCheatServices.Length);
        foreach (var (product, services) in KnownAntiCheatServices)
        {
            string? detectedSvc = services.FirstOrDefault(s =>
                WindowsRegistryReader.KeyExists(WindowsNativeMethods.HkeyLocalMachine, $@"SYSTEM\CurrentControlSet\Services\{s}"));

            results.Add(new AntiCheatComponentInfo(
                Name: product,
                ServiceOrDriverName: detectedSvc ?? services[0],
                Detected: detectedSvc is not null,
                AdvisoryNote: "Informational only; kernel anti-cheat may conflict with multi-session play."));
        }

        return results;
    }
}
