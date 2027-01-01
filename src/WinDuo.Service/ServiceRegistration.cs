using Microsoft.Extensions.DependencyInjection;
using WinDuo.Core.Abstractions;
using WinDuo.Core.Ipc;
using WinDuo.Core.Platform;
using WinDuo.Core.Services;
using WinDuo.Core.Watchdog;
using WinDuo.Integrations.SlimFreeRdp;
using WinDuo.Integrations.Sunshine;
using WinDuo.Windows;

namespace WinDuo.Service;

public sealed record WinDuoServiceOptions(
    string ConfigFilePath,
    string DataDirectory,
    string DependenciesDirectory,
    string SunshineExecutablePath,
    string SlimFreeRdpExecutablePath,
    string PipeName = WinDuoIpcConstants.DefaultPipeName)
{
    public static WinDuoServiceOptions CreateDefault(string? rootDirectory = null)
    {
        string root = string.IsNullOrWhiteSpace(rootDirectory)
            ? (OperatingSystem.IsWindows() ? @"C:\ProgramData\WinDuo" : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".winduo"))
            : rootDirectory;

        string deps = Path.Combine(root, "deps");
        return new WinDuoServiceOptions(
            ConfigFilePath: Path.Combine(root, "winduo.json"),
            DataDirectory: Path.Combine(root, "data"),
            DependenciesDirectory: deps,
            SunshineExecutablePath: OperatingSystem.IsWindows()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Sunshine", "sunshine.exe")
                : Path.Combine(deps, "Sunshine", "sunshine.exe"),
            SlimFreeRdpExecutablePath: Path.Combine(deps, "SlimFreeRDP", "wfreerdp.exe"));
    }
}

public static class ServiceRegistration
{
    public static IServiceCollection AddWinDuoRuntime(this IServiceCollection services, WinDuoServiceOptions options)
    {
        services.AddSingleton(options);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<SessionEventJournal>();
        services.AddSingleton<IConfigurationStore>(_ => new JsonConfigurationStore(options.ConfigFilePath));
        services.AddSingleton<PortAllocator>();
        services.AddSingleton<IRdpClientAdapter, SlimFreeRdpAdapter>();
        services.AddSingleton<IStreamingHostAdapter>(_ => new SunshineAdapter(options.SunshineExecutablePath));

        if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<ISecureDesktopProbe, WindowsSecureDesktopProbe>();
            services.AddSingleton<ISessionPlatform>(sp =>
            {
                if (!OperatingSystem.IsWindows())
                {
                    throw new PlatformNotSupportedException("WindowsSessionPlatform requires Windows 11.");
                }

                return new WindowsSessionPlatform(secureDesktopProbe: sp.GetRequiredService<ISecureDesktopProbe>());
            });
            services.AddSingleton<IProcessRunner, WindowsProcessRunner>();
            services.AddSingleton<ICredentialStore>(new WindowsCredentialStore(Path.Combine(options.DataDirectory, "credentials")));
            services.AddSingleton<IWindowsAccountManager, WindowsAccountManager>();
            services.AddSingleton<IHostProbe, WindowsHostProbe>();
            services.AddSingleton<IAudioSessionRouter, WindowsAudioSessionRouter>();
            services.AddSingleton<IProfileIsolationManager, WindowsProfileIsolationManager>();
            services.AddSingleton<IControllerIsolationBackend, WindowsControllerIsolationBackend>();
            services.AddSingleton<IGpuMonitor>(sp =>
            {
                if (!OperatingSystem.IsWindows())
                {
                    throw new PlatformNotSupportedException("WindowsGpuMonitor requires Windows 11.");
                }

                return new WindowsGpuMonitor(
                    sp.GetRequiredService<IProcessRunner>(),
                    streamingHostConfigRoot: Path.Combine(options.DataDirectory, "sunshine"),
                    timeProvider: sp.GetRequiredService<TimeProvider>());
            });
            services.AddSingleton<INamedPipeServerFactory>(new WindowsPipeServerFactory());
        }
        else
        {
            // Never register fake/stub production implementations on Linux: fail loudly instead.
            services.AddSingleton<ISecureDesktopProbe, UnsupportedSecureDesktopProbe>();
            services.AddSingleton<ISessionPlatform, UnsupportedSessionPlatform>();
            services.AddSingleton<IProcessRunner, UnsupportedProcessRunner>();
            services.AddSingleton<ICredentialStore, UnsupportedCredentialStore>();
            services.AddSingleton<IWindowsAccountManager, UnsupportedWindowsAccountManager>();
            services.AddSingleton<IAudioSessionRouter, UnsupportedAudioSessionRouter>();
            services.AddSingleton<IProfileIsolationManager, UnsupportedProfileIsolationManager>();
            services.AddSingleton<IControllerIsolationBackend, UnsupportedControllerIsolationBackend>();
            services.AddSingleton<IGpuMonitor, UnsupportedGpuMonitor>();
            services.AddSingleton<INamedPipeServerFactory, CrossPlatformPipeServerFactory>();
        }

        services.AddSingleton<IControllerRouter, ControllerOwnershipManager>();

        services.AddSingleton<ISessionLifecycleHook>(sp => new ProfileIsolationHook(
            sp.GetRequiredService<IProfileIsolationManager>(),
            options.DataDirectory,
            sp.GetRequiredService<SessionEventJournal>()));

        services.AddSingleton<ISessionLifecycleHook>(sp => new AudioSessionHook(
            sp.GetRequiredService<IAudioSessionRouter>(),
            sp.GetRequiredService<SessionEventJournal>()));

        services.AddSingleton<ISessionLifecycleHook>(sp => new ControllerSessionHook(
            sp.GetRequiredService<IControllerRouter>(),
            sp.GetRequiredService<SessionEventJournal>()));

        services.AddSingleton(sp => new OrchestratorOptions(
            RdpClientExecutable: options.SlimFreeRdpExecutablePath,
            StreamingHostConfigRoot: Path.Combine(options.DataDirectory, "sunshine"),
            ProcessStopTimeout: TimeSpan.FromSeconds(10),
            LogoffOnStop: true));

        services.AddSingleton<SessionOrchestrator>();
        services.AddSingleton<InstanceManager>();
        services.AddSingleton(WatchdogPolicyOptions.Default);
        services.AddSingleton<GpuWatchdogEngine>();
        services.AddSingleton(new WinDuoIpcServerOptions(PipeName: options.PipeName));
        services.AddSingleton<WinDuoIpcServer>();
        return services;
    }
}
