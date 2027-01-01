using WinDuo.Core.Domain;
using WinDuo.Core.Ipc;
using WinDuo.Core.Services;

namespace WinDuo.Manager;

public enum TrayHealthIndicator
{
    ServiceOffline = 0,
    Idle = 1,
    Running = 2,
    Degraded = 3,
    Faulted = 4
}

public sealed record InstanceItemViewModel(
    string InstanceName,
    SessionState State,
    bool CanStart,
    bool CanStop,
    bool CanRecover,
    int? WindowsSessionId,
    string? LoopbackAddress,
    int? SunshineBasePort,
    bool ClientConnected,
    string PreferredGpuLabel,
    bool CpuAffinityEnabled,
    long CpuAffinityMask,
    string? LastError);

/// <summary>
/// UI-agnostic tray ViewModel for <c>WinDuo.Manager</c> (#13).
/// Talks <b>exclusively</b> to <c>WinDuo.Service</c> over <see cref="IWinDuoServiceClient"/>
/// (named pipe <c>WinDuo.Control.v1</c>) and contains zero session-orchestration logic.
/// </summary>
public sealed class TrayManagerViewModel(IWinDuoServiceClient serviceClient)
{
    private IReadOnlyList<InstanceItemViewModel> _instances = [];

    public event EventHandler? StateChanged;

    public IReadOnlyList<InstanceItemViewModel> Instances => _instances;
    public TrayHealthIndicator Indicator { get; private set; } = TrayHealthIndicator.ServiceOffline;
    public bool IsServiceReachable { get; private set; }
    public bool IsBusy { get; private set; }
    public string StatusBanner { get; private set; } = "Connecting to WinDuoService...";
    public string? LastError { get; private set; }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        SetBusy(true);
        try
        {
            var summaries = await serviceClient.ListInstancesAsync(cancellationToken);
            _instances = summaries.Select(MapInstance).ToList();
            IsServiceReachable = true;
            LastError = null;
            Indicator = ComputeIndicator(_instances);
            StatusBanner = BuildStatusBanner(_instances);
        }
        catch (WinDuoServiceUnavailableException ex)
        {
            IsServiceReachable = false;
            Indicator = TrayHealthIndicator.ServiceOffline;
            LastError = ex.Message;
            StatusBanner = ex.Reason switch
            {
                ServiceUnavailableReason.AccessDenied => "WinDuoService access denied (run Manager elevated).",
                ServiceUnavailableReason.NotRunning => "WinDuoService is stopped.",
                _ => "WinDuoService is unresponsive."
            };
        }
        catch (WinDuoIpcCommunicationException ex)
        {
            IsServiceReachable = false;
            Indicator = TrayHealthIndicator.ServiceOffline;
            LastError = ex.Message;
            StatusBanner = "Lost IPC connection to WinDuoService.";
        }
        finally
        {
            SetBusy(false);
        }
    }

    public async Task<bool> StartInstanceAsync(string instanceName, CancellationToken cancellationToken = default) =>
        await ExecuteLifecycleCommandAsync(
            instanceName,
            (name, ct) => serviceClient.StartInstanceAsync(name, ct),
            cancellationToken);

    public async Task<bool> StopInstanceAsync(string instanceName, CancellationToken cancellationToken = default) =>
        await ExecuteLifecycleCommandAsync(
            instanceName,
            (name, ct) => serviceClient.StopInstanceAsync(name, ct),
            cancellationToken);

    public async Task<bool> RecoverInstanceAsync(string instanceName, CancellationToken cancellationToken = default) =>
        await ExecuteLifecycleCommandAsync(
            instanceName,
            (name, ct) => serviceClient.RecoverInstanceAsync(name, ct),
            cancellationToken);

    public async Task<IpcLogsResult> LoadRecentLogsAsync(
        string? instanceName = null,
        int last = 50,
        CancellationToken cancellationToken = default)
    {
        if (last <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(last), "Log count must be positive.");
        }

        return await serviceClient.GetLogsAsync(instanceName, last, cancellationToken);
    }

    private async Task<bool> ExecuteLifecycleCommandAsync(
        string instanceName,
        Func<InstanceName, CancellationToken, Task> command,
        CancellationToken cancellationToken)
    {
        if (!InstanceName.TryParse(instanceName, out var parsed, out string error))
        {
            LastError = error;
            RaiseStateChanged();
            return false;
        }

        SetBusy(true);
        try
        {
            await command(parsed, cancellationToken);
            LastError = null;
            await RefreshInternalAsync(cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is WinDuoServiceUnavailableException or WinDuoIpcCommunicationException or InvalidOperationException or PlatformNotSupportedException or KeyNotFoundException)
        {
            LastError = ex.Message;
            if (ex is WinDuoServiceUnavailableException or WinDuoIpcCommunicationException)
            {
                IsServiceReachable = false;
                Indicator = TrayHealthIndicator.ServiceOffline;
                StatusBanner = "WinDuoService unavailable.";
            }

            return false;
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task RefreshInternalAsync(CancellationToken cancellationToken)
    {
        var summaries = await serviceClient.ListInstancesAsync(cancellationToken);
        _instances = summaries.Select(MapInstance).ToList();
        IsServiceReachable = true;
        Indicator = ComputeIndicator(_instances);
        StatusBanner = BuildStatusBanner(_instances);
    }

    private void SetBusy(bool busy)
    {
        IsBusy = busy;
        RaiseStateChanged();
    }

    private void RaiseStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

    private static InstanceItemViewModel MapInstance(InstanceSummary summary)
    {
        var state = summary.Runtime?.State ?? SessionState.Stopped;
        string gpuLabel = !string.IsNullOrWhiteSpace(summary.Profile.Gpu.PreferredAdapterName)
            ? summary.Profile.Gpu.PreferredAdapterName
            : (!string.IsNullOrWhiteSpace(summary.Profile.Gpu.PreferredAdapterLuid)
                ? summary.Profile.Gpu.PreferredAdapterLuid
                : "Auto");

        return new InstanceItemViewModel(
            InstanceName: summary.Profile.Name,
            State: state,
            CanStart: state is SessionState.Stopped or SessionState.Faulted,
            CanStop: state is SessionState.Running or SessionState.Degraded or SessionState.Recovering or SessionState.Faulted,
            CanRecover: state is SessionState.Running or SessionState.Degraded or SessionState.Faulted,
            WindowsSessionId: summary.Runtime?.WindowsSessionId,
            LoopbackAddress: summary.Runtime?.Network?.LoopbackAddress,
            SunshineBasePort: summary.Runtime?.Network?.SunshineBasePort,
            ClientConnected: summary.Runtime?.ClientConnected ?? false,
            PreferredGpuLabel: gpuLabel,
            CpuAffinityEnabled: summary.Profile.CpuAffinity.Enabled,
            CpuAffinityMask: summary.Profile.CpuAffinity.ProcessorMask,
            LastError: summary.Runtime?.LastError);
    }

    private static TrayHealthIndicator ComputeIndicator(IReadOnlyList<InstanceItemViewModel> items)
    {
        if (items.Any(i => i.State == SessionState.Faulted))
        {
            return TrayHealthIndicator.Faulted;
        }

        if (items.Any(i => i.State is SessionState.Degraded or SessionState.Recovering))
        {
            return TrayHealthIndicator.Degraded;
        }

        if (items.Any(i => i.State is SessionState.Running or SessionState.Starting))
        {
            return TrayHealthIndicator.Running;
        }

        return TrayHealthIndicator.Idle;
    }

    private static string BuildStatusBanner(IReadOnlyList<InstanceItemViewModel> items)
    {
        int running = items.Count(i => i.State == SessionState.Running);
        int faulted = items.Count(i => i.State == SessionState.Faulted);
        int degraded = items.Count(i => i.State is SessionState.Degraded or SessionState.Recovering);

        if (faulted > 0)
        {
            return $"{faulted} instance(s) faulted; {running} running.";
        }

        if (degraded > 0)
        {
            return $"{degraded} instance(s) degraded/recovering; {running} running.";
        }

        return running > 0
            ? $"{running} of {items.Count} instance(s) running."
            : $"WinDuoService ready ({items.Count} profile(s), all stopped).";
    }
}
