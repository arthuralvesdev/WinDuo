using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WinDuo.Core.Services;

namespace WinDuo.Service;

/// <summary>
/// Hosted background worker for <c>WinDuoService</c>.
/// Loads configuration on startup, supervises active <c>winduo-*</c> instances, and tears down
/// all active sessions cleanly when the Windows Service Control Manager stops the service.
/// </summary>
public sealed partial class WinDuoWorker(
    InstanceManager instanceManager,
    SessionEventJournal journal,
    ILogger<WinDuoWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var instances = await instanceManager.ListInstancesAsync(stoppingToken);
        journal.Record("service", SessionEventLevel.Info, $"WinDuo service started with {instances.Count} configured profile(s).");
        LogServiceStarted(logger, instances.Count);

        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal service shutdown signal.
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        journal.Record("service", SessionEventLevel.Info, "WinDuo service stopping; shutting down active sessions.");
        LogServiceStopping(logger);
        await instanceManager.StopAllActiveAsync(cancellationToken);
        await base.StopAsync(cancellationToken);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "WinDuo service started with {ProfileCount} configured profile(s).")]
    private static partial void LogServiceStarted(ILogger logger, int profileCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "WinDuo service stopping; shutting down active sessions.")]
    private static partial void LogServiceStopping(ILogger logger);
}
