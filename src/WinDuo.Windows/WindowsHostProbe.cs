using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;

namespace WinDuo.Windows;

/// <summary>
/// Windows 11 host probe for WinDuo Doctor ([W]/[V]).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsHostProbe : IHostProbe
{
    public Task<HostCapabilities> ProbeAsync(CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("WindowsHostProbe requires Windows 11.");
        }

        // Detailed WMI/DXGI/Registry hardware probing is collected on Windows via diagnose-host.ps1
        // and will be expanded natively during W4 Windows validation ([V]).
        var caps = new HostCapabilities(
            OperatingSystem: RuntimeInformation.OSDescription,
            OsVersion: Environment.OSVersion.Version.ToString(),
            IsWindows: true,
            IsElevated: Environment.IsPrivilegedProcess,
            LogicalProcessorCount: Environment.ProcessorCount,
            Gpus: [],
            Displays: [],
            AudioEndpoints: [],
            MultiRdp: new MultiRdpStatus(false, false, false, "Run scripts/diagnose-host.ps1 on Windows 11 for full TermWrap/registry probe."),
            UacPolicy: new UacPolicyInfo(true, 5, true, false),
            AntiCheatComponents: []);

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
}
