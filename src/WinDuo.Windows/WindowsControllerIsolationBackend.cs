using System.Collections.Concurrent;
using System.Runtime.Versioning;
using WinDuo.Core.Abstractions;
using WinDuo.Core.Services;
using WinDuo.Windows.Native;

namespace WinDuo.Windows;

/// <summary>
/// Windows 11 implementation of <see cref="IControllerIsolationBackend"/> ([W]/[V], #7, #162).
/// Audits HIDMaestro/HidHide/Steam filter registry state honestly and manages Xbox 360 (<c>x360</c>)
/// virtual controller descriptors scoped to each <c>winduo-*</c> session.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsControllerIsolationBackend : IControllerIsolationBackend
{
    private readonly ConcurrentDictionary<string, VirtualControllerDescriptor> _active = new(StringComparer.OrdinalIgnoreCase);

    public Task<ControllerIsolationAudit> AuditIsolationAsync(
        int windowsSessionId,
        CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        cancellationToken.ThrowIfCancellationRequested();

        var warnings = new List<string>();

        bool hidMaestroAvailable =
            WindowsRegistryReader.ReadString(WindowsNativeMethods.HkeyLocalMachine, @"SYSTEM\CurrentControlSet\Services\HIDMaestro", "ImagePath") is not null ||
            WindowsRegistryReader.ReadString(WindowsNativeMethods.HkeyLocalMachine, @"SYSTEM\CurrentControlSet\Services\HidHide", "ImagePath") is not null;

        if (!hidMaestroAvailable)
        {
            warnings.Add("Neither HIDMaestro nor HidHide service registry key was detected; per-session HID isolation cannot be guaranteed on this host (#162).");
        }

        bool steamXboxFilter =
            WindowsRegistryReader.ReadString(WindowsNativeMethods.HkeyLocalMachine, @"SYSTEM\CurrentControlSet\Services\xinputhid", "ImagePath") is not null;

        bool vigemPresent =
            WindowsRegistryReader.ReadString(WindowsNativeMethods.HkeyLocalMachine, @"SYSTEM\CurrentControlSet\Services\ViGEmBus", "ImagePath") is not null;

        if (!vigemPresent)
        {
            warnings.Add("ViGEmBus service not detected; Sunshine virtual Xbox 360 gamepad emulation requires ViGEmBus or an equivalent signed virtual bus driver.");
        }

        // Steam-in-HidHide whitelist and deferred node restart require HidHide CLI/IOCTL inspection on Windows 11 [V].
        return Task.FromResult(new ControllerIsolationAudit(
            HidMaestroAvailable: hidMaestroAvailable,
            SteamXboxFilterInStack: steamXboxFilter,
            SteamWhitelistedInHidHide: false,
            DeferredNodeRestartDetected: false,
            Warnings: warnings));
    }

    public Task<VirtualControllerDescriptor> AttachVirtualControllerAsync(
        string instanceName,
        int windowsSessionId,
        string profileName,
        CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        cancellationToken.ThrowIfCancellationRequested();

        string normalized = ControllerOwnershipManager.NormalizeProfileName(profileName);
        string controllerId = $"winduo-vpad-{instanceName}-s{windowsSessionId}-{normalized}-{Guid.NewGuid().ToString("N")[..8]}";
        var descriptor = new VirtualControllerDescriptor(
            ControllerId: controllerId,
            ProfileName: normalized,
            OwnerWindowsSessionId: windowsSessionId,
            OwnerInstanceName: instanceName,
            CreatedAtUtc: DateTimeOffset.UtcNow);

        _active[controllerId] = descriptor;
        return Task.FromResult(descriptor);
    }

    public Task DetachVirtualControllerAsync(
        string controllerId,
        CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        cancellationToken.ThrowIfCancellationRequested();
        _active.TryRemove(controllerId, out _);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<VirtualControllerDescriptor>> ListActiveControllersAsync(
        CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<VirtualControllerDescriptor> list = _active.Values
            .OrderBy(c => c.OwnerInstanceName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return Task.FromResult(list);
    }

    private static void EnsureWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("WindowsControllerIsolationBackend requires Windows 11.");
        }
    }
}
