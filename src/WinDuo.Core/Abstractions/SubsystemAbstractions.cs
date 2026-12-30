using WinDuo.Core.Domain;

namespace WinDuo.Core.Abstractions;

public enum TelemetryProbeStatus
{
    /// <summary>All telemetry fields were read from live OS/GPU sources.</summary>
    Available = 0,

    /// <summary>Some fields were read from live sources; null fields are unknown.</summary>
    Partial = 1,

    /// <summary>Telemetry probe is not yet implemented on this platform; null fields must not be guessed.</summary>
    NotImplemented = 2,

    /// <summary>Telemetry probe failed transiently; null fields are unknown.</summary>
    Unavailable = 3
}

public enum GpuResourceReleaseOutcome
{
    Released = 0,
    NothingToRelease = 1,
    RefusedNotOwned = 2,
    NotImplemented = 3,
    Failed = 4
}

public sealed record GpuResourceReleaseResult(
    GpuResourceReleaseOutcome Outcome,
    int? ReleasedProcessId = null,
    string? Note = null);

/// <summary>
/// Per-session GPU and streaming telemetry. Nullable fields explicitly represent unknown/unprobed
/// values rather than invented zeros or booleans.
/// </summary>
public sealed record GpuSessionTelemetry(
    string InstanceName,
    int? WindowsSessionId,
    TelemetryProbeStatus ProbeStatus,
    string? AdapterLuid,
    double? GpuUtilizationPercent,
    long? AllocatedVramMb,
    bool? EncoderSessionActive,
    bool? ClientConnected,
    bool? CaptureStalledOrBlackFrame,
    DateTimeOffset SampledAtUtc,
    string? DiagnosticNote = null);

public interface IGpuMonitor
{
    Task<GpuSessionTelemetry> SampleSessionAsync(
        SessionRuntimeInfo session,
        CancellationToken cancellationToken = default);

    Task<GpuResourceReleaseResult> ReleaseOrphanedGpuResourcesAsync(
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
