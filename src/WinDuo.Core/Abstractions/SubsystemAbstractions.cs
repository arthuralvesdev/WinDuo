using WinDuo.Core.Domain;

namespace WinDuo.Core.Abstractions;

public sealed record GpuSessionTelemetry(
    string InstanceName,
    int? WindowsSessionId,
    string? AdapterLuid,
    double GpuUtilizationPercent,
    long AllocatedVramMb,
    bool EncoderSessionActive,
    bool ClientConnected,
    bool CaptureStalledOrBlackFrame,
    DateTimeOffset SampledAtUtc);

public interface IGpuMonitor
{
    Task<GpuSessionTelemetry> SampleSessionAsync(
        SessionRuntimeInfo session,
        CancellationToken cancellationToken = default);

    Task ReleaseOrphanedGpuResourcesAsync(
        SessionRuntimeInfo session,
        CancellationToken cancellationToken = default);
}

public sealed record VirtualControllerDescriptor(
    string ControllerId,
    string ProfileName,
    int OwnerWindowsSessionId,
    string OwnerInstanceName,
    DateTimeOffset CreatedAtUtc);

public sealed record ControllerIsolationAudit(
    bool HidMaestroAvailable,
    bool SteamXboxFilterInStack,
    bool SteamWhitelistedInHidHide,
    bool DeferredNodeRestartDetected,
    IReadOnlyList<string> Warnings);

public interface IControllerIsolationBackend
{
    Task<ControllerIsolationAudit> AuditIsolationAsync(
        int windowsSessionId,
        CancellationToken cancellationToken = default);

    Task<VirtualControllerDescriptor> AttachVirtualControllerAsync(
        string instanceName,
        int windowsSessionId,
        string profileName,
        CancellationToken cancellationToken = default);

    Task DetachVirtualControllerAsync(
        string controllerId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<VirtualControllerDescriptor>> ListActiveControllersAsync(
        CancellationToken cancellationToken = default);
}

public interface IStreamingHostAdapter
{
    string DependencyName { get; }
    string LicenseSpdx { get; }
    Task<ManagedProcessSpec> BuildLaunchSpecAsync(
        SessionProfile profile,
        NetworkAllocation network,
        int windowsSessionId,
        string configDirectory,
        CancellationToken cancellationToken = default);
}

public interface IRdpClientAdapter
{
    string DependencyName { get; }
    string LicenseSpdx { get; }

    /// <summary>Builds the headless RDP client launch. The password goes through standard input, never the command line.</summary>
    ManagedProcessSpec BuildHeadlessConnectSpec(
        SessionProfile profile,
        NetworkAllocation network,
        string executablePath,
        SensitiveString password);
}
