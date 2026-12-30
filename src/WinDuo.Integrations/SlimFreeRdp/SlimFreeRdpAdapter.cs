using System.Globalization;
using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;

namespace WinDuo.Integrations.SlimFreeRdp;

/// <summary>
/// Builds the command line for SlimFreeRDP's headless <c>wfreerdp.exe</c>
/// (https://github.com/OpenstreamCo/SlimFreeRDP, Apache-2.0), using only options its README
/// lists as kept, plus FreeRDP's <c>/from-stdin</c> so the password never reaches the command line.
/// </summary>
public sealed class SlimFreeRdpAdapter : IRdpClientAdapter
{
    public string DependencyName => "SlimFreeRDP";

    public string LicenseSpdx => "Apache-2.0";

    public ManagedProcessSpec BuildHeadlessConnectSpec(
        SessionProfile profile,
        NetworkAllocation network,
        string executablePath,
        SensitiveString password)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentNullException.ThrowIfNull(password);

        if (!System.Net.IPAddress.TryParse(network.LoopbackAddress, out var ip) || !System.Net.IPAddress.IsLoopback(ip))
        {
            throw new ArgumentException($"RDP target '{network.LoopbackAddress}' must be a loopback address.", nameof(network));
        }

        if (network.LoopbackAddress == "127.0.0.1")
        {
            throw new ArgumentException("Windows refuses loopback RDP to 127.0.0.1; use 127.0.0.2 or higher.", nameof(network));
        }

        var d = profile.Display;
        string target = network.RdpPort == 3389
            ? network.LoopbackAddress
            : $"{network.LoopbackAddress}:{network.RdpPort.ToString(CultureInfo.InvariantCulture)}";

        var args = new List<string>
        {
            $"/v:{target}",
            $"/u:{profile.WindowsAccountName}",
            "/d:.",
            "/from-stdin:force",
            "/cert:ignore",
            $"/w:{d.Width.ToString(CultureInfo.InvariantCulture)}",
            $"/h:{d.Height.ToString(CultureInfo.InvariantCulture)}",
            "/bpp:32",
            $"/scale-desktop:{d.DpiScalePercent.ToString(CultureInfo.InvariantCulture)}",
            "/network:lan",
            "/audio-mode:redirect",
            "/sound:sys:winmm",
        };

        if (!string.IsNullOrWhiteSpace(profile.Audio.MicrophoneDeviceId))
        {
            args.Add($"/microphone:sys:winmm,dev:{profile.Audio.MicrophoneDeviceId}");
        }

        args.Add("+disable-output");
        args.Add("/log-level:WARN");

        foreach (string a in args)
        {
            if (a.Contains('\n', StringComparison.Ordinal) || a.Contains('"', StringComparison.Ordinal))
            {
                throw new ArgumentException($"Invalid character in RDP argument '{a}'.", nameof(profile));
            }
        }

        return new ManagedProcessSpec(
            ExecutablePath: executablePath,
            Arguments: args,
            WorkingDirectory: Path.GetDirectoryName(executablePath),
            TargetWindowsSessionId: 0,
            RunHidden: true,
            StandardInput: new SensitiveString(password.Reveal() + Environment.NewLine));
    }
}
