using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;

namespace WinDuo.Core.Platform;

/// <summary>
/// Registered on non-Windows hosts. Every operation fails loudly so nothing can pretend to have
/// created a Windows session on Linux.
/// </summary>
public sealed class UnsupportedSessionPlatform : ISessionPlatform
{
    private const string Message = "This operation needs Windows 11 (WTS sessions, RDP, desktop APIs). It is not available on this OS.";

    public bool IsSupportedOnCurrentOs => false;

    public Task<WindowsSessionHandle> EnsureSessionAsync(SessionLaunchRequest request, CancellationToken cancellationToken = default) => throw new PlatformNotSupportedException(Message);

    public Task<DesktopAccessState> QueryDesktopAccessAsync(int windowsSessionId, CancellationToken cancellationToken = default) => throw new PlatformNotSupportedException(Message);

    public Task<int?> QueryDpiScaleAsync(int windowsSessionId, CancellationToken cancellationToken = default) => throw new PlatformNotSupportedException(Message);

    public Task<DpiNormalizationResult> NormalizeDpiAsync(int windowsSessionId, int targetDpiScalePercent, CancellationToken cancellationToken = default) => throw new PlatformNotSupportedException(Message);

    public Task LogoffSessionAsync(int windowsSessionId, CancellationToken cancellationToken = default) => throw new PlatformNotSupportedException(Message);
}

public sealed class UnsupportedCredentialStore : ICredentialStore
{
    private const string Message = "Credential storage uses Windows DPAPI and is not available on this OS.";

    public Task<SensitiveString> GetOrCreatePasswordAsync(string accountName, CancellationToken cancellationToken = default) => throw new PlatformNotSupportedException(Message);

    public Task DeleteAsync(string accountName, CancellationToken cancellationToken = default) => throw new PlatformNotSupportedException(Message);
}

public sealed class UnsupportedWindowsAccountManager : IWindowsAccountManager
{
    private const string Message = "Local Windows account provisioning is only supported on Windows 11.";

    public Task EnsureManagedAccountAsync(InstanceName instance, SensitiveString password, CancellationToken cancellationToken = default) => throw new PlatformNotSupportedException(Message);
}

public sealed class UnsupportedProcessRunner : IProcessRunner
{
    private const string Message = "Windows session-targeted process orchestration is only supported on Windows 11.";

    public Task<ManagedProcessHandle> StartAsync(ManagedProcessSpec spec, CancellationToken cancellationToken = default) => throw new PlatformNotSupportedException(Message);

    public Task<bool> IsRunningAsync(int processId, CancellationToken cancellationToken = default) => throw new PlatformNotSupportedException(Message);

    public Task StopAsync(int processId, TimeSpan gracefulTimeout, CancellationToken cancellationToken = default) => throw new PlatformNotSupportedException(Message);

    public Task<ProcessStopOutcome> StopVerifiedAsync(
        ManagedProcessHandle expectedProcess,
        TimeSpan gracefulTimeout,
        CancellationToken cancellationToken = default) => throw new PlatformNotSupportedException(Message);
}

public sealed class UnsupportedAudioSessionRouter : IAudioSessionRouter
{
    private const string Message = "Windows per-session audio routing is only supported on Windows 11.";

    public Task<AudioRoutingHandle> EstablishAsync(AudioRoutingPlan plan, CancellationToken cancellationToken = default) => throw new PlatformNotSupportedException(Message);

    public Task TeardownAsync(AudioRoutingHandle handle, CancellationToken cancellationToken = default) => throw new PlatformNotSupportedException(Message);
}

public sealed class UnsupportedProfileIsolationManager : IProfileIsolationManager
{
    private const string Message = "Windows per-session user profile ACL isolation is only supported on Windows 11.";

    public Task<IsolatedProfileLayout> EnsureIsolatedProfileAsync(
        InstanceName instance,
        SessionProfile profile,
        string baseDataDirectory,
        CancellationToken cancellationToken = default) => throw new PlatformNotSupportedException(Message);

    public Task ReleaseIsolatedProfileAsync(IsolatedProfileLayout layout, CancellationToken cancellationToken = default) => throw new PlatformNotSupportedException(Message);
}

public sealed class UnsupportedGpuMonitor : IGpuMonitor
{
    private const string Message = "GPU session monitoring and orphaned GPU resource cleanup require Windows 11.";

    public Task<GpuSessionTelemetry> SampleSessionAsync(SessionRuntimeInfo session, CancellationToken cancellationToken = default) =>
        throw new PlatformNotSupportedException(Message);

    public Task<GpuResourceReleaseResult> ReleaseOrphanedGpuResourcesAsync(SessionRuntimeInfo session, CancellationToken cancellationToken = default) =>
        throw new PlatformNotSupportedException(Message);
}

public sealed class UnsupportedSecureDesktopProbe : ISecureDesktopProbe
{
    private const string Message = "Secure Desktop / lock-screen probing requires Windows 11.";

    public Task<SecureDesktopObservation> ProbeSessionAsync(
        int windowsSessionId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new SecureDesktopObservation(
            windowsSessionId,
            SecureDesktopProbeStatus.NotImplemented,
            SecureDesktopKind.Unknown,
            DiagnosticNote: Message));
}

public sealed class UnsupportedControllerIsolationBackend : IControllerIsolationBackend
{
    private const string Message = "Per-session virtual controller isolation requires Windows 11.";

    public Task<ControllerIsolationAudit> AuditIsolationAsync(int windowsSessionId, CancellationToken cancellationToken = default) =>
        throw new PlatformNotSupportedException(Message);

    public Task<VirtualControllerDescriptor> AttachVirtualControllerAsync(string instanceName, int windowsSessionId, string profileName, CancellationToken cancellationToken = default) =>
        throw new PlatformNotSupportedException(Message);

    public Task DetachVirtualControllerAsync(string controllerId, CancellationToken cancellationToken = default) =>
        throw new PlatformNotSupportedException(Message);

    public Task<IReadOnlyList<VirtualControllerDescriptor>> ListActiveControllersAsync(CancellationToken cancellationToken = default) =>
        throw new PlatformNotSupportedException(Message);
}
