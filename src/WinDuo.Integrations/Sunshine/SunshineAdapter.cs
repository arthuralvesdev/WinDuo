using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;

namespace WinDuo.Integrations.Sunshine;

/// <summary>
/// Runs Sunshine (GPL-3.0) as a separate process inside the instance's Windows session:
/// <c>sunshine.exe &lt;configDir&gt;\sunshine.conf</c>. WinDuo never links Sunshine code.
/// </summary>
public sealed class SunshineAdapter(string sunshineExecutablePath) : IStreamingHostAdapter
{
    public string DependencyName => "Sunshine";

    public string LicenseSpdx => "GPL-3.0";

    public string ExecutablePath { get; } = sunshineExecutablePath;

    public async Task<ManagedProcessSpec> BuildLaunchSpecAsync(
        SessionProfile profile,
        NetworkAllocation network,
        int windowsSessionId,
        string configDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configDirectory);
        if (windowsSessionId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(windowsSessionId), "Sunshine must run in an interactive user session, never session 0.");
        }

        if (profile.EnforceSdrBaseline && profile.Display.ColorMode != ColorMode.Sdr)
        {
            throw new InvalidOperationException($"Profile '{profile.Name}' requests HDR while the SDR baseline is enforced.");
        }

        Directory.CreateDirectory(Path.Combine(configDirectory, "credentials"));
        string confPath = Path.Combine(configDirectory, "sunshine.conf");
        string? existing = File.Exists(confPath) ? await File.ReadAllTextAsync(confPath, cancellationToken) : null;
        var managed = SunshineConfigBuilder.BuildManagedValues(profile, network, configDirectory);
        await File.WriteAllTextAsync(confPath, SunshineConfigBuilder.Merge(existing, managed), cancellationToken);

        string appsPath = Path.Combine(configDirectory, "apps.json");
        if (!File.Exists(appsPath))
        {
            await File.WriteAllTextAsync(appsPath, "{\n  \"env\": {},\n  \"apps\": [\n    { \"name\": \"Desktop\", \"image-path\": \"desktop.png\" }\n  ]\n}\n", cancellationToken);
        }

        return new ManagedProcessSpec(
            ExecutablePath: ExecutablePath,
            Arguments: [confPath],
            WorkingDirectory: Path.GetDirectoryName(ExecutablePath),
            TargetWindowsSessionId: windowsSessionId,
            RunHidden: true);
    }
}
