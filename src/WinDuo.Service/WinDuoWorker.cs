using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WinDuo.Core.Abstractions;
using WinDuo.Core.Ipc;
using WinDuo.Core.Services;
using WinDuo.Core.Watchdog;

namespace WinDuo.Service;

/// <summary>
/// Hosted background worker for <c>WinDuoService</c>.
/// Loads configuration on startup, serves control requests over the named-pipe IPC server,
/// runs the periodic GPU watchdog loop over WinDuo-managed sessions, and tears down all active
/// sessions cleanly when the Windows Service Control Manager stops the service.
/// </summary>
public sealed partial class WinDuoWorker(
    InstanceManager instanceManager,
    IConfigurationStore configStore,
    WinDuoIpcServer ipcServer,
    GpuWatchdogEngine watchdog,
    SessionEventJournal journal,
    ILogger<WinDuoWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var config = await configStore.LoadAsync(stoppingToken);
        var instances = await instanceManager.ListInstancesAsync(stoppingToken);
        journal.Record("service", SessionEventLevel.Info, $"WinDuo service started with {instances.Count} configured profile(s); IPC pipe '{ipcServer.PipeName}'.");
        LogServiceStarted(logger, instances.Count, ipcServer.PipeName);

        TimeSpan pollInterval = config.WatchdogPollInterval > TimeSpan.Zero
            ? config.WatchdogPollInterval
            : TimeSpan.FromSeconds(5);

        Task watchdogTask = RunWatchdogLoopAsync(pollInterval, stoppingToken);
        Task ipcTask = ipcServer.RunAsync(stoppingToken);

        await Task.WhenAll(ipcTask, watchdogTask);
    }

    private async Task RunWatchdogLoopAsync(TimeSpan pollInterval, CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(pollInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await watchdog.RunCycleAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
#pragma warning disable CA1031 // Watchdog tick failure must not terminate the service or IPC listener.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    journal.Record("watchdog", SessionEventLevel.Error, $"Watchdog cycle error: {ex.Message}");
                    LogWatchdogError(logger, ex.Message);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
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

    [LoggerMessage(Level = LogLevel.Error, Message = "GPU watchdog cycle failed: {Error}")]
    private static partial void LogWatchdogError(ILogger logger, string error);
}
