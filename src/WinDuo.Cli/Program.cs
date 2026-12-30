using Microsoft.Extensions.DependencyInjection;
using WinDuo.Cli;
using WinDuo.Core.Abstractions;
using WinDuo.Core.Ipc;
using WinDuo.Core.Services;
using WinDuo.Diagnostics;
using WinDuo.Windows;

string rootDir = OperatingSystem.IsWindows()
    ? @"C:\ProgramData\WinDuo"
    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".winduo");

string configPath = Environment.GetEnvironmentVariable("WINDUO_CONFIG") ?? Path.Combine(rootDir, "winduo.json");
string pipeName = Environment.GetEnvironmentVariable("WINDUO_PIPE") ?? WinDuoIpcConstants.DefaultPipeName;
string depsDir = Path.Combine(rootDir, "deps");
string sunshineExe = OperatingSystem.IsWindows()
    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Sunshine", "sunshine.exe")
    : Path.Combine(depsDir, "Sunshine", "sunshine.exe");
string slimFreeRdpExe = Path.Combine(depsDir, "SlimFreeRDP", "wfreerdp.exe");

var services = new ServiceCollection();
services.AddSingleton<IConfigurationStore>(_ => new JsonConfigurationStore(configPath));
IPipeEndpointProbe pipeProbe = OperatingSystem.IsWindows()
    ? new WindowsPipeEndpointProbe()
    : new CrossPlatformPipeEndpointProbe();
services.AddSingleton<IWinDuoServiceClient>(_ => new WinDuoIpcClient(pipeName, endpointProbe: pipeProbe));
services.AddSingleton(_ => DoctorEngine.CreateDefault());

if (OperatingSystem.IsWindows())
{
    services.AddSingleton<IHostProbe>(new WindowsHostProbe());
}
else
{
    services.AddSingleton<IHostProbe, CrossPlatformHostProbe>();
}

using var provider = services.BuildServiceProvider();
var cli = new CliApplication(
    provider.GetRequiredService<IWinDuoServiceClient>(),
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
