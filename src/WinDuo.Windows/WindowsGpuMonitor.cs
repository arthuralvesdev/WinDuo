using System.Globalization;
using System.Runtime.Versioning;
using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;
using WinDuo.Core.Watchdog;
using WinDuo.Windows.Native;

namespace WinDuo.Windows;

/// <summary>
/// Windows 11 implementation of <see cref="IGpuMonitor"/>.
/// <para>
/// Honesty boundary: DXGI/PDH per-process GPU engine utilization, VRAM allocation, encoder session
/// activity, and Sunshine client connection probes are not yet implemented in native C#. Those
/// fields explicitly return <c>null</c> with <see cref="TelemetryProbeStatus.NotImplemented"/> so
/// the watchdog never acts on invented zeros or booleans.
/// </para>
/// <para>
/// Ownership boundary: <see cref="ReleaseOrphanedGpuResourcesAsync"/> strictly refuses to touch any
/// process not tracked by WinDuo under a <c>winduo-*</c> session and verifies via
/// <c>ProcessIdToSessionId</c> that the PID still belongs to the tracked Windows session before
/// terminating (preventing termination of a reused PID).
/// </para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsGpuMonitor(
    IProcessRunner processRunner,
    TimeProvider? timeProvider = null,
    TimeSpan? processStopTimeout = null) : IGpuMonitor
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly TimeSpan _stopTimeout = processStopTimeout ?? TimeSpan.FromSeconds(10);

    public async Task<GpuSessionTelemetry> SampleSessionAsync(
        SessionRuntimeInfo session,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("WindowsGpuMonitor requires Windows 11.");
        }

        ArgumentNullException.ThrowIfNull(session);

        string processNote = "No tracked streaming host PID.";
        if (session.StreamingHostProcessId is int pid && WatchdogOwnershipGuard.CanTerminateProcess(session, pid))
        {
            bool running = await processRunner.IsRunningAsync(pid, cancellationToken);
            if (!running)
            {
                processNote = $"Tracked streaming host PID {pid} is not running.";
            }
            else if (WindowsNativeMethods.ProcessIdToSessionId(unchecked((uint)pid), out uint actualSessionId))
            {
                processNote = session.WindowsSessionId is int expectedSid && actualSessionId == (uint)expectedSid
                    ? $"Tracked streaming host PID {pid} verified in WTS session {actualSessionId}."
                    : $"Tracked streaming host PID {pid} belongs to WTS session {actualSessionId} (expected {session.WindowsSessionId?.ToString(CultureInfo.InvariantCulture) ?? "none"}).";
            }
            else
            {
                processNote = $"Tracked streaming host PID {pid} could not be mapped to a WTS session.";
            }
        }

        return new GpuSessionTelemetry(
            InstanceName: session.InstanceName,
            WindowsSessionId: session.WindowsSessionId,
            ProbeStatus: TelemetryProbeStatus.NotImplemented,
            AdapterLuid: null,
            GpuUtilizationPercent: null,
            AllocatedVramMb: null,
            EncoderSessionActive: null,
            ClientConnected: null,
            CaptureStalledOrBlackFrame: null,
            SampledAtUtc: _time.GetUtcNow(),
            DiagnosticNote: $"{processNote} DXGI/PDH GPU engine, VRAM, encoder, and Moonlight client probes are not yet implemented in C# (returning unknown/null).");
    }

    public async Task<GpuResourceReleaseResult> ReleaseOrphanedGpuResourcesAsync(
        SessionRuntimeInfo session,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("WindowsGpuMonitor requires Windows 11.");
        }

        ArgumentNullException.ThrowIfNull(session);

        if (!WatchdogOwnershipGuard.IsManagedInstanceName(session.InstanceName))
        {
            return new GpuResourceReleaseResult(
                GpuResourceReleaseOutcome.RefusedNotOwned,
                Note: $"Refusing GPU cleanup for non-WinDuo instance '{session.InstanceName}'.");
        }

        if (session.StreamingHostProcessId is not int pid)
        {
            return new GpuResourceReleaseResult(
                GpuResourceReleaseOutcome.NothingToRelease,
                Note: "No tracked streaming host process ID to release.");
        }

        if (!WatchdogOwnershipGuard.CanTerminateProcess(session, pid))
        {
            return new GpuResourceReleaseResult(
                GpuResourceReleaseOutcome.RefusedNotOwned,
                Note: $"Refusing to stop PID {pid}: not owned by WinDuo session '{session.InstanceName}'.");
        }

        if (session.WindowsSessionId is not int expectedSid ||
            !WatchdogOwnershipGuard.CanLogoffSession(session, expectedSid))
        {
            return new GpuResourceReleaseResult(
                GpuResourceReleaseOutcome.RefusedNotOwned,
                Note: $"Refusing to stop PID {pid}: tracked WTS session ID is missing or invalid.");
        }

        if (!await processRunner.IsRunningAsync(pid, cancellationToken))
        {
            return new GpuResourceReleaseResult(
                GpuResourceReleaseOutcome.NothingToRelease,
                Note: $"Tracked streaming host PID {pid} already exited.");
        }

        // Guard against Windows PID reuse: verify the process still lives in WinDuo's tracked session.
        if (!WindowsNativeMethods.ProcessIdToSessionId(unchecked((uint)pid), out uint actualSid) ||
            actualSid != (uint)expectedSid)
        {
            return new GpuResourceReleaseResult(
                GpuResourceReleaseOutcome.RefusedNotOwned,
                Note: $"Refusing to stop PID {pid}: process is no longer in WinDuo WTS session {expectedSid} (possible PID reuse).");
        }

        var expectedHandle = new ManagedProcessHandle(pid, string.Empty, DateTimeOffset.UnixEpoch, expectedSid);
        var outcome = await processRunner.StopVerifiedAsync(expectedHandle, _stopTimeout, cancellationToken);
        return outcome switch
        {
            ProcessStopOutcome.Stopped => new GpuResourceReleaseResult(
                GpuResourceReleaseOutcome.Released,
                ReleasedProcessId: pid,
                Note: $"Stopped WinDuo-owned streaming host PID {pid} in WTS session {expectedSid}."),
            ProcessStopOutcome.AlreadyExited => new GpuResourceReleaseResult(
                GpuResourceReleaseOutcome.NothingToRelease,
                Note: $"Tracked streaming host PID {pid} already exited."),
            _ => new GpuResourceReleaseResult(
                GpuResourceReleaseOutcome.RefusedNotOwned,
                Note: $"Refusing to stop PID {pid}: process ownership check failed (possible PID reuse).")
        };
    }
}
