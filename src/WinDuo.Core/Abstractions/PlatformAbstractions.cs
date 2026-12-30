using WinDuo.Core.Domain;

namespace WinDuo.Core.Abstractions;

public sealed record ManagedProcessSpec(
    string ExecutablePath,
    IReadOnlyList<string> Arguments,
    string? WorkingDirectory = null,
    IReadOnlyDictionary<string, string>? EnvironmentVariables = null,
    int? TargetWindowsSessionId = null,
    bool RunHidden = true);

public sealed record ManagedProcessHandle(
    int ProcessId,
    string ExecutablePath,
    DateTimeOffset StartedAtUtc);

public interface IProcessRunner
{
    Task<ManagedProcessHandle> StartAsync(ManagedProcessSpec spec, CancellationToken cancellationToken = default);
    Task<bool> IsRunningAsync(int processId, CancellationToken cancellationToken = default);
    Task StopAsync(int processId, TimeSpan gracefulTimeout, CancellationToken cancellationToken = default);
}

public sealed record SessionLaunchRequest(
    InstanceName Instance,
    SessionProfile Profile,
    NetworkAllocation Network);

public sealed record WindowsSessionHandle(
    int WindowsSessionId,
    string AccountName,
    string ProfilePath,
    DesktopAccessState DesktopAccess,
    SessionIntegrityLevel AgentIntegrity);

public interface ISessionPlatform
{
    bool IsSupportedOnCurrentOs { get; }
    Task<WindowsSessionHandle> EnsureSessionAsync(SessionLaunchRequest request, CancellationToken cancellationToken = default);
    Task<DesktopAccessState> QueryDesktopAccessAsync(int windowsSessionId, CancellationToken cancellationToken = default);
    Task<int> QueryDpiScaleAsync(int windowsSessionId, CancellationToken cancellationToken = default);
    Task NormalizeDpiAsync(int windowsSessionId, int targetDpiScalePercent, CancellationToken cancellationToken = default);
    Task LogoffSessionAsync(int windowsSessionId, CancellationToken cancellationToken = default);
}

public interface IHostProbe
{
    Task<HostCapabilities> ProbeAsync(CancellationToken cancellationToken = default);
    Task<bool> IsPortAvailableAsync(string bindAddress, int port, CancellationToken cancellationToken = default);
    Task<bool> FileExistsAsync(string path, CancellationToken cancellationToken = default);
}

public interface IConfigurationStore
{
    Task<WinDuoConfiguration> LoadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(WinDuoConfiguration configuration, CancellationToken cancellationToken = default);
}
