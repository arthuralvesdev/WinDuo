using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WinDuo.Core.Ipc;
using WinDuo.Core.Services;

namespace WinDuo.Service;

/// <summary>
/// Hosted background worker for <c>WinDuoService</c>.
/// Loads configuration on startup, serves control requests over the named-pipe IPC server,
/// and tears down all active sessions cleanly when the Windows Service Control Manager stops the service.
/// </summary>
public sealed partial class WinDuoWorker(
    InstanceManager instanceManager,
    WinDuoIpcServer ipcServer,
    SessionEventJournal journal,
    ILogger<WinDuoWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var instances = await instanceManager.ListInstancesAsync(stoppingToken);
        journal.Record("service", SessionEventLevel.Info, $"WinDuo service started with {instances.Count} configured profile(s); IPC pipe '{ipcServer.PipeName}'.");
        LogServiceStarted(logger, instances.Count, ipcServer.PipeName);

        await ipcServer.RunAsync(stoppingToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        journal.Record("service", SessionEventLevel.Info, "WinDuo service stopping; shutting down active sessions.");
        LogServiceStopping(logger);
        await base.StopAsync(cancellationToken);
        await instanceManager.StopAllActiveAsync(cancellationToken);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "WinDuo service started with {ProfileCount} configured profile(s) on pipe '{PipeName}'.")]
    private static partial void LogServiceStarted(ILogger logger, int profileCount, string pipeName);

    [LoggerMessage(Level = LogLevel.Information, Message = "WinDuo service stopping; shutting down active sessions.")]
    private static partial void LogServiceStopping(ILogger logger);
}
