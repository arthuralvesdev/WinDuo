using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using WinDuo.Service;

var builder = Host.CreateApplicationBuilder(args);

if (OperatingSystem.IsWindows())
{
    builder.Services.AddWindowsService(options => options.ServiceName = "WinDuoService");
}

builder.Services.AddWinDuoRuntime(WinDuoServiceOptions.CreateDefault());
builder.Services.AddHostedService<WinDuoWorker>();

using var host = builder.Build();
await host.RunAsync();
