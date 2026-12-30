using Microsoft.Extensions.DependencyInjection;
using WinDuo.Cli;
using WinDuo.Core.Abstractions;
using WinDuo.Core.Platform;
using WinDuo.Core.Services;
using WinDuo.Diagnostics;
using WinDuo.Integrations.SlimFreeRdp;
using WinDuo.Integrations.Sunshine;
using WinDuo.Windows;

string rootDir = OperatingSystem.IsWindows()
    ? @"C:\ProgramData\WinDuo"
    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".winduo");

string configPath = Environment.GetEnvironmentVariable("WINDUO_CONFIG") ?? Path.Combine(rootDir, "winduo.json");
string dataDir = Path.Combine(rootDir, "data");
string depsDir = Path.Combine(rootDir, "deps");
string sunshineExe = OperatingSystem.IsWindows()
    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Sunshine", "sunshine.exe")
    : Path.Combine(depsDir, "Sunshine", "sunshine.exe");
string slimFreeRdpExe = Path.Combine(depsDir, "SlimFreeRDP", "wfreerdp.exe");

var services = new ServiceCollection();
services.AddSingleton(TimeProvider.System);
services.AddSingleton<SessionEventJournal>();
services.AddSingleton<IConfigurationStore>(_ => new JsonConfigurationStore(configPath));
services.AddSingleton<PortAllocator>();
services.AddSingleton<IRdpClientAdapter, SlimFreeRdpAdapter>();
services.AddSingleton<IStreamingHostAdapter>(_ => new SunshineAdapter(sunshineExe));
services.AddSingleton(_ => DoctorEngine.CreateDefault());

if (OperatingSystem.IsWindows())
{
    services.AddSingleton<ISessionPlatform>(new WindowsSessionPlatform());
    services.AddSingleton<IProcessRunner, WindowsProcessRunner>();
    services.AddSingleton<ICredentialStore>(new WindowsCredentialStore(Path.Combine(dataDir, "credentials")));
    services.AddSingleton<IWindowsAccountManager, WindowsAccountManager>();
    services.AddSingleton<IAudioSessionRouter, WindowsAudioSessionRouter>();
    services.AddSingleton<IProfileIsolationManager, WindowsProfileIsolationManager>();
    services.AddSingleton<IHostProbe>(new WindowsHostProbe());
}
else
{
    services.AddSingleton<ISessionPlatform, UnsupportedSessionPlatform>();
    services.AddSingleton<IProcessRunner, UnsupportedProcessRunner>();
    services.AddSingleton<ICredentialStore, UnsupportedCredentialStore>();
    services.AddSingleton<IWindowsAccountManager, UnsupportedWindowsAccountManager>();
    services.AddSingleton<IAudioSessionRouter, UnsupportedAudioSessionRouter>();
    services.AddSingleton<IProfileIsolationManager, UnsupportedProfileIsolationManager>();
    services.AddSingleton<IHostProbe, CrossPlatformHostProbe>();
}

services.AddSingleton<ISessionLifecycleHook>(sp => new ProfileIsolationHook(
    sp.GetRequiredService<IProfileIsolationManager>(),
    dataDir,
    sp.GetRequiredService<SessionEventJournal>()));

services.AddSingleton<ISessionLifecycleHook>(sp => new AudioSessionHook(
    sp.GetRequiredService<IAudioSessionRouter>(),
    sp.GetRequiredService<SessionEventJournal>()));

services.AddSingleton(new OrchestratorOptions(
    RdpClientExecutable: slimFreeRdpExe,
    StreamingHostConfigRoot: Path.Combine(dataDir, "sunshine"),
    ProcessStopTimeout: TimeSpan.FromSeconds(10),
    LogoffOnStop: true));

services.AddSingleton<SessionOrchestrator>();
services.AddSingleton<InstanceManager>();

using var provider = services.BuildServiceProvider();
var cli = new CliApplication(
    provider.GetRequiredService<InstanceManager>(),
    provider.GetRequiredService<IConfigurationStore>(),
    Console.Out,
    Console.Error,
    doctorHandler: async (doctorArgs, ct) =>
    {
        string format = "text";
        for (int i = 0; i < doctorArgs.Length; i++)
        {
            if (doctorArgs[i] == "--format" && i + 1 < doctorArgs.Length)
            {
                format = doctorArgs[i + 1];
                i++;
            }
        }

        var config = await provider.GetRequiredService<IConfigurationStore>().LoadAsync(ct);
        var report = await provider.GetRequiredService<DoctorEngine>().RunAsync(
            config,
            provider.GetRequiredService<IHostProbe>(),
            sunshineExe,
            slimFreeRdpExe,
            ct);

        Console.Out.WriteLine(DoctorReportFormatter.Format(report, format));
        return report.HasFailures ? 1 : 0;
    });

return await cli.RunAsync(args);
