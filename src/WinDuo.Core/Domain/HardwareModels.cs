namespace WinDuo.Core.Domain;

public sealed record GpuAdapterInfo(
    string Luid,
    string Name,
    string Vendor,
    long DedicatedVideoMemoryMb,
    int PciBus,
    int PciDevice,
    int PciFunction,
    bool SupportsHardwareEncoding,
    bool IsIntegrated);

public sealed record DisplayTopologyInfo(
    string DeviceName,
    int Width,
    int Height,
    int RefreshRateHz,
    int DpiScalePercent,
    bool IsVirtualDisplay,
    bool HdrEnabled);

public sealed record AudioEndpointInfo(
    string EndpointId,
    string FriendlyName,
    bool IsCapture,
    bool IsDefault);

public sealed record UacPolicyInfo(
    bool UacEnabled,
    int ConsentPromptBehaviorAdmin,
    bool PromptOnSecureDesktop,
    bool DisableLockWorkstationPolicy);

public sealed record AntiCheatComponentInfo(
    string Name,
    string ServiceOrDriverName,
    bool Detected,
    string AdvisoryNote);

public sealed record MultiRdpStatus(
    bool RdpEnabled,
    bool? TermServiceRunning,
    bool TermWrapInstalled,
    bool? TermWrapOffsetMatched,
    string? Details,
    bool? SingleSessionPerUserDisabled = null);

/// <summary>
/// Snapshot of host hardware and OS policies. Nullable sections distinguish "not probed / unknown"
/// (<c>null</c>) from an actual probed empty result so WinDuo Doctor never emits false passes or
/// false failures.
/// </summary>
public sealed record HostCapabilities(
    string OperatingSystem,
    string OsVersion,
    bool IsWindows,
    bool IsElevated,
    int LogicalProcessorCount,
    IReadOnlyList<GpuAdapterInfo>? Gpus,
    IReadOnlyList<DisplayTopologyInfo>? Displays,
    IReadOnlyList<AudioEndpointInfo>? AudioEndpoints,
    MultiRdpStatus? MultiRdp,
    UacPolicyInfo? UacPolicy,
    IReadOnlyList<AntiCheatComponentInfo>? AntiCheatComponents);
