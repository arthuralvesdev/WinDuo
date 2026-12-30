using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;

namespace WinDuo.Diagnostics;

/// <summary>
/// Cross-platform <see cref="IHostProbe"/> for Linux/macOS development hosts.
/// Reports real OS, CPU, TCP port availability, and filesystem existence, while setting
/// <see cref="HostCapabilities.IsWindows"/> to <c>false</c> so Windows-only Doctor checks are
/// cleanly skipped rather than faked.
/// </summary>
public sealed class CrossPlatformHostProbe : IHostProbe
{
    public Task<HostCapabilities> ProbeAsync(CancellationToken cancellationToken = default)
    {
        var caps = new HostCapabilities(
            OperatingSystem: RuntimeInformation.OSDescription,
            OsVersion: Environment.OSVersion.Version.ToString(),
            IsWindows: OperatingSystem.IsWindows(),
            IsElevated: Environment.IsPrivilegedProcess,
            LogicalProcessorCount: Environment.ProcessorCount,
            Gpus: [],
            Displays: [],
            AudioEndpoints: [],
            MultiRdp: new MultiRdpStatus(false, false, false, "Not applicable on non-Windows OS."),
            UacPolicy: new UacPolicyInfo(false, 0, false, false),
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
