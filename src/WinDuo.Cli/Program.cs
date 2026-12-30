using Microsoft.Extensions.DependencyInjection;
using WinDuo.Cli;
using WinDuo.Core.Abstractions;
using WinDuo.Core.Platform;
using WinDuo.Core.Services;
using WinDuo.Integrations.SlimFreeRdp;
using WinDuo.Integrations.Sunshine;
using WinDuo.Windows;

string rootDir = OperatingSystem.IsWindows()
    ? @"C:\ProgramData\WinDuo"
    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".winduo");

string configPath = Environment.GetEnvironmentVariable("WINDUO_CONFIG") ?? Path.Combine(rootDir, "winduo.json");
string dataDir = Path.Combine(rootDir, "data");
string depsDir = Path.Combine(rootDir, "deps");

var services = new ServiceCollection();
services.AddSingleton(TimeProvider.System);
services.AddSingleton<SessionEventJournal>();
services.AddSingleton<IConfigurationStore>(_ => new JsonConfigurationStore(configPath));
services.AddSingleton<PortAllocator>();
services.AddSingleton<IRdpClientAdapter, SlimFreeRdpAdapter>();
services.AddSingleton<IStreamingHostAdapter>(_ => new SunshineAdapter(
    OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Sunshine", "sunshine.exe")
        : Path.Combine(depsDir, "Sunshine", "sunshine.exe")));

if (OperatingSystem.IsWindows())
{
    services.AddSingleton<ISessionPlatform>(new WindowsSessionPlatform());
    services.AddSingleton<IProcessRunner, WindowsProcessRunner>();
    services.AddSingleton<ICredentialStore>(new WindowsCredentialStore(Path.Combine(dataDir, "credentials")));
    services.AddSingleton<IAudioSessionRouter, WindowsAudioSessionRouter>();
    services.AddSingleton<IProfileIsolationManager, WindowsProfileIsolationManager>();
}
else
{
    services.AddSingleton<ISessionPlatform, UnsupportedSessionPlatform>();
    services.AddSingleton<IProcessRunner, UnsupportedProcessRunner>();
    services.AddSingleton<ICredentialStore, UnsupportedCredentialStore>();
    services.AddSingleton<IAudioSessionRouter, UnsupportedAudioSessionRouter>();
    services.AddSingleton<IProfileIsolationManager, UnsupportedProfileIsolationManager>();
}

services.AddSingleton<ISessionLifecycleHook>(sp => new ProfileIsolationHook(
    sp.GetRequiredService<IProfileIsolationManager>(),
    dataDir,
    sp.GetRequiredService<SessionEventJournal>()));

services.AddSingleton<ISessionLifecycleHook>(sp => new AudioSessionHook(
    sp.GetRequiredService<IAudioSessionRouter>(),
    sp.GetRequiredService<SessionEventJournal>()));

services.AddSingleton(new OrchestratorOptions(
    RdpClientExecutable: Path.Combine(depsDir, "SlimFreeRDP", "wfreerdp.exe"),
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
    Console.Error);

return await cli.RunAsync(args);
