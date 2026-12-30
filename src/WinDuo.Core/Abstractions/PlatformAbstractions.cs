using WinDuo.Core.Domain;

namespace WinDuo.Core.Abstractions;

/// <summary>A secret that never appears in <see cref="object.ToString"/>, logs, or record printing.</summary>
public sealed class SensitiveString
{
    private readonly string _value;

    public SensitiveString(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        _value = value;
    }

    public string Reveal() => _value;

    public override string ToString() => "***";
}

public sealed record ManagedProcessSpec(
    string ExecutablePath,
    IReadOnlyList<string> Arguments,
    string? WorkingDirectory = null,
    IReadOnlyDictionary<string, string>? EnvironmentVariables = null,
    int? TargetWindowsSessionId = null,
    bool RunHidden = true,
    SensitiveString? StandardInput = null,
    long? ProcessorAffinityMask = null);

public enum ProcessStopOutcome
{
    Stopped = 0,
    AlreadyExited = 1,
    RefusedOwnershipMismatch = 2
}

public sealed record ManagedProcessHandle(
    int ProcessId,
    string ExecutablePath,
    DateTimeOffset StartedAtUtc,
    int? WindowsSessionId = null);

public interface IProcessRunner
{
    Task<ManagedProcessHandle> StartAsync(ManagedProcessSpec spec, CancellationToken cancellationToken = default);
    Task<bool> IsRunningAsync(int processId, CancellationToken cancellationToken = default);
    Task StopAsync(int processId, TimeSpan gracefulTimeout, CancellationToken cancellationToken = default);

    /// <summary>
    /// Verifies that <paramref name="expectedProcess"/> still refers to the same process launched by
    /// WinDuo (matching WTS session ID, executable name, and creation timestamp to defend against PID
    /// reuse) before terminating it.
    /// </summary>
    Task<ProcessStopOutcome> StopVerifiedAsync(
        ManagedProcessHandle expectedProcess,
        TimeSpan gracefulTimeout,
        CancellationToken cancellationToken = default);
}

public sealed record SessionLaunchRequest(
    InstanceName Instance,
    SessionProfile Profile,
    NetworkAllocation Network);

public sealed record WindowsSessionHandle(
    int WindowsSessionId,
    string AccountName,
    string? ProfilePath,
    DesktopAccessState DesktopAccess,
    SessionIntegrityLevel AgentIntegrity);

public enum DpiNormalizationOutcome
{
    Applied = 0,
    NotImplemented = 1,
    Failed = 2
}

public sealed record DpiNormalizationResult(
    DpiNormalizationOutcome Outcome,
    string? Note = null);

public interface ISessionPlatform
{
    bool IsSupportedOnCurrentOs { get; }

    /// <summary>Waits until the RDP-created Windows session for the profile's account exists and is logged on.</summary>
    Task<WindowsSessionHandle> EnsureSessionAsync(SessionLaunchRequest request, CancellationToken cancellationToken = default);

    Task<DesktopAccessState> QueryDesktopAccessAsync(int windowsSessionId, CancellationToken cancellationToken = default);

    /// <summary>Returns the session's active DPI scale percent, or <c>null</c> when it cannot be read.</summary>
    Task<int?> QueryDpiScaleAsync(int windowsSessionId, CancellationToken cancellationToken = default);

    Task<DpiNormalizationResult> NormalizeDpiAsync(int windowsSessionId, int targetDpiScalePercent, CancellationToken cancellationToken = default);
    Task LogoffSessionAsync(int windowsSessionId, CancellationToken cancellationToken = default);
}

/// <summary>Stores generated passwords for <c>winduo-*</c> local accounts (DPAPI on Windows).</summary>
public interface ICredentialStore
{
    Task<SensitiveString> GetOrCreatePasswordAsync(string accountName, CancellationToken cancellationToken = default);
    Task DeleteAsync(string accountName, CancellationToken cancellationToken = default);
}

/// <summary>
/// Creates or updates WinDuo-owned <c>winduo-*</c> local Windows accounts and ensures membership in
/// Remote Desktop Users. Refuses to touch any account not created by WinDuo.
/// </summary>
public interface IWindowsAccountManager
{
    Task EnsureManagedAccountAsync(InstanceName instance, SensitiveString password, CancellationToken cancellationToken = default);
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
