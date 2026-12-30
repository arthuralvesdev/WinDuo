using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;
using WinDuo.Windows.Native;

namespace WinDuo.Windows;

/// <summary>
/// Windows 11 host probe for WinDuo Doctor ([W]/[V]).
/// Reads real Windows registry values for UAC/lock policies, TermWrap/RDP configuration, and
/// informational AntiCheat service presence. Leaves hardware subsystems not yet probed natively
/// (DXGI GPUs, displays, CoreAudio endpoints) as <c>null</c> so Doctor reports <c>Unknown</c>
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

        var caps = new HostCapabilities(
            OperatingSystem: RuntimeInformation.OSDescription,
            OsVersion: Environment.OSVersion.Version.ToString(),
            IsWindows: true,
            IsElevated: Environment.IsPrivilegedProcess,
            LogicalProcessorCount: Environment.ProcessorCount,
            // DXGI GPU topology, DisplayConfig monitors, and CoreAudio endpoints are not yet probed natively in C#.
            // Returning null causes Doctor to emit DiagnosticSeverity.Unknown instead of fake Pass/Fail.
            Gpus: null,
            Displays: null,
            AudioEndpoints: null,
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

        string? serviceDll = WindowsRegistryReader.ReadString(
            WindowsNativeMethods.HkeyLocalMachine,
            @"SYSTEM\CurrentControlSet\Services\TermService\Parameters",
            "ServiceDll");

        bool? termServiceRunning = TryQueryServiceRunning("TermService");

        if (denyTs is null && serviceDll is null && termServiceRunning is null)
        {
            return null;
        }

        bool rdpEnabled = denyTs == 0;
        bool termWrapInstalled = !string.IsNullOrWhiteSpace(serviceDll) &&
            serviceDll.Contains("TermWrap", StringComparison.OrdinalIgnoreCase);

        // Live TermWrap offset match requires reading Application Event Log; keep null (Unknown) rather than guessing.
        return new MultiRdpStatus(
            RdpEnabled: rdpEnabled,
            TermServiceRunning: termServiceRunning,
            TermWrapInstalled: termWrapInstalled,
            TermWrapOffsetMatched: null,
            Details: $"ServiceDll={serviceDll ?? "<unreadable>"}, fDenyTSConnections={denyTs?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "<unreadable>"}, TermServiceRunning={termServiceRunning?.ToString() ?? "<unreadable>"}");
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
