using WinDuo.Core.Abstractions;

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

    public Task<Domain.DesktopAccessState> QueryDesktopAccessAsync(int windowsSessionId, CancellationToken cancellationToken = default) => throw new PlatformNotSupportedException(Message);

    public Task<int> QueryDpiScaleAsync(int windowsSessionId, CancellationToken cancellationToken = default) => throw new PlatformNotSupportedException(Message);

    public Task NormalizeDpiAsync(int windowsSessionId, int targetDpiScalePercent, CancellationToken cancellationToken = default) => throw new PlatformNotSupportedException(Message);

    public Task LogoffSessionAsync(int windowsSessionId, CancellationToken cancellationToken = default) => throw new PlatformNotSupportedException(Message);
}

public sealed class UnsupportedCredentialStore : ICredentialStore
{
    private const string Message = "Credential storage uses Windows DPAPI and is not available on this OS.";

    public Task<SensitiveString> GetOrCreatePasswordAsync(string accountName, CancellationToken cancellationToken = default) => throw new PlatformNotSupportedException(Message);

    public Task DeleteAsync(string accountName, CancellationToken cancellationToken = default) => throw new PlatformNotSupportedException(Message);
}
