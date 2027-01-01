using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;
using WinDuo.Core.Platform;
using WinDuo.Core.Services;
using WinDuo.Core.Watchdog;
using WinDuo.TestDoubles;
using Xunit;

namespace WinDuo.Watchdog.Tests;

public sealed class GpuWatchdogEngineTests
{
    private readonly ManualTimeProvider _time = new();
    private readonly FakeSessionPlatform _platform = new();
    private readonly FakeProcessRunner _processes = new();
    private readonly FakeGpuMonitor _gpu;
    private readonly SessionEventJournal _journal = new();

    public GpuWatchdogEngineTests()
    {
        _gpu = new FakeGpuMonitor(_time);
    }

    private (SessionOrchestrator Orchestrator, GpuWatchdogEngine Watchdog) CreateHarness(
        WatchdogPolicyOptions? policy = null,
        IGpuMonitor? customGpuMonitor = null,
        ISecureDesktopProbe? secureDesktopProbe = null)
    {
        var orchestrator = new SessionOrchestrator(
            new PortAllocator(),
            _platform,
            _processes,
            new FakeRdpAdapter(),
            new FakeStreamingHost(),
            new FakeCredentialStore(),
            new OrchestratorOptions("wfreerdp.exe", "/tmp/winduo-watchdog-test", TimeSpan.FromSeconds(1)),
            _journal,
            _time);

        var watchdog = new GpuWatchdogEngine(
            orchestrator,
            _platform,
            _processes,
            customGpuMonitor ?? _gpu,
            _journal,
            policy ?? WatchdogPolicyOptions.Default,
            _time,
            secureDesktopProbe);

        return (orchestrator, watchdog);
    }

    [Fact]
    public async Task PostDisconnect_IdleGpuAllocatedPastTimeout_ReleasesOnlyWinDuoStreamingHost()
    {
        var (orchestrator, watchdog) = CreateHarness(new WatchdogPolicyOptions(IdleGpuReleaseTimeout: TimeSpan.FromSeconds(30)));
        var started = await orchestrator.StartAsync(Profiles.Seat("winduo-seat1"));
        int rdpPid = started.RdpClientProcessId!.Value;
        int streamingPid = started.StreamingHostProcessId!.Value;

        // Register a foreign/unrelated process in FakeProcessRunner to verify watchdog never touches it.
        var foreignProc = await _processes.StartAsync(new ManagedProcessSpec("notepad.exe", [], TargetWindowsSessionId: 1));

        // 1. Client connected and streaming -> Healthy.
        _gpu.ClientConnected = true;
        _gpu.EncoderSessionActive = true;
        _gpu.AllocatedVramMb = 512;
        var cycle1 = await watchdog.RunCycleAsync();
        Assert.Single(cycle1.Sessions);
        Assert.Equal(SessionHealthStatus.Healthy, cycle1.Sessions[0].HealthStatus);

        // 2. Moonlight disconnects abruptly while encoder & VRAM stay allocated.
        _gpu.ClientConnected = false;
        var cycle2 = await watchdog.RunCycleAsync();
        Assert.Equal(SessionHealthStatus.Healthy, cycle2.Sessions[0].HealthStatus);
        Assert.Equal("none", cycle2.Sessions[0].ActionTaken);

        // 3. 20 seconds later (< 30s timeout) -> still waiting, no premature kill.
        _time.Advance(TimeSpan.FromSeconds(20));
        var cycle3 = await watchdog.RunCycleAsync();
        Assert.Equal("none", cycle3.Sessions[0].ActionTaken);
        Assert.True(await _processes.IsRunningAsync(streamingPid));

        // 4. 10 more seconds (total 30s >= timeout) -> watchdog releases idle GPU by stopping ONLY streaming host.
        _time.Advance(TimeSpan.FromSeconds(10));
        var cycle4 = await watchdog.RunCycleAsync();
        Assert.Equal(SessionHealthStatus.IdleGpuAllocated, cycle4.Sessions[0].HealthStatus);
        Assert.Equal(WatchdogRecommendedAction.ReleaseIdleGpu, cycle4.Sessions[0].RecommendedAction);
        Assert.StartsWith("released-idle-gpu:", cycle4.Sessions[0].ActionTaken, StringComparison.Ordinal);

        Assert.False(await _processes.IsRunningAsync(streamingPid));
        Assert.True(await _processes.IsRunningAsync(rdpPid));
        Assert.True(await _processes.IsRunningAsync(foreignProc.ProcessId));
        Assert.Single(_gpu.ReleaseCalls);
        Assert.Empty(_platform.LoggedOff);

        // 5. During cooldown (< 2s default), intentionally suspended streaming host is NOT treated as a crash.
        _time.Advance(TimeSpan.FromSeconds(1));
        var cycle5 = await watchdog.RunCycleAsync();
        Assert.Equal(SessionHealthStatus.Healthy, cycle5.Sessions[0].HealthStatus);
        Assert.Equal("none", cycle5.Sessions[0].ActionTaken);

        // 6. Once rearm cooldown (2s) elapses, watchdog automatically rearms a fresh streaming host so
        // a new Moonlight client can connect again without any manual 'winduo recover'.
        _time.Advance(TimeSpan.FromSeconds(1));
        var cycle6 = await watchdog.RunCycleAsync();
        Assert.Equal(WatchdogRecommendedAction.RearmStreamingHost, cycle6.Sessions[0].RecommendedAction);
        Assert.Equal("rearmed-streaming-host", cycle6.Sessions[0].ActionTaken);

        var rearmed = orchestrator.GetSession(InstanceName.Parse("winduo-seat1"))!;
        Assert.Equal(SessionState.Running, rearmed.State);
        Assert.NotNull(rearmed.StreamingHostProcessId);
        Assert.NotEqual(streamingPid, rearmed.StreamingHostProcessId);
        Assert.True(await _processes.IsRunningAsync(rearmed.StreamingHostProcessId.Value));

        // 7. New client connects without any manual command -> session is Healthy and streaming again.
        _gpu.ClientConnected = true;
        _gpu.EncoderSessionActive = true;
        _gpu.AllocatedVramMb = 480;
        var cycle7 = await watchdog.RunCycleAsync();
        Assert.Equal(SessionHealthStatus.Healthy, cycle7.Sessions[0].HealthStatus);
        Assert.Equal("none", cycle7.Sessions[0].ActionTaken);
        Assert.True(orchestrator.GetSession(InstanceName.Parse("winduo-seat1"))!.ClientConnected);
    }

    [Fact]
    public async Task ReusedPid_IsNeverTerminated_InSuspendRestartOrStop()
    {
        var (orchestrator, _) = CreateHarness();
        var seat = InstanceName.Parse("winduo-seat1");
        var started = await orchestrator.StartAsync(Profiles.Seat("winduo-seat1"));
        int originalStreamingPid = started.StreamingHostProcessId!.Value;
        int originalRdpPid = started.RdpClientProcessId!.Value;

        // Simulate Sunshine crashing and Windows reusing its PID for an unrelated console process.
        _processes.Crash(originalStreamingPid);
        _processes.SimulatePidReuse(originalStreamingPid, "game-on-console.exe", newWindowsSessionId: 1);

        // Path 1: SuspendStreamingAsync must refuse to kill the reused PID.
        var suspendOutcome = await orchestrator.SuspendStreamingAsync(seat, "idle GPU cleanup");
        Assert.Equal(ProcessStopOutcome.RefusedOwnershipMismatch, suspendOutcome);
        Assert.True(await _processes.IsRunningAsync(originalStreamingPid));
        Assert.DoesNotContain(originalStreamingPid, _processes.Stopped);
        Assert.Contains(originalStreamingPid, _processes.RefusedOwnershipStops);

        // Path 2: RestartStreamingHostAsync starts a fresh streaming host while leaving reused PID untouched.
        var restarted = await orchestrator.RestartStreamingHostAsync(seat, "rearm");
        int newStreamingPid = restarted.StreamingHostProcessId!.Value;
        Assert.NotEqual(originalStreamingPid, newStreamingPid);
        Assert.True(await _processes.IsRunningAsync(originalStreamingPid));

        // Path 3: Simulate RDP PID also being reused before StopAsync -> StopAsync must NOT kill either reused PID.
        _processes.Crash(originalRdpPid);
        _processes.SimulatePidReuse(originalRdpPid, "explorer.exe", newWindowsSessionId: 1);

        await orchestrator.StopAsync(seat);
        Assert.True(await _processes.IsRunningAsync(originalStreamingPid));
        Assert.True(await _processes.IsRunningAsync(originalRdpPid));
        Assert.False(await _processes.IsRunningAsync(newStreamingPid));
        Assert.DoesNotContain(originalRdpPid, _processes.Stopped);
    }

    [Fact]
    public async Task RestartStreamingHost_RemovesOldPidCompensation_SoStopNeverAttemptsOldPid()
    {
        var (orchestrator, _) = CreateHarness();
        var seat = InstanceName.Parse("winduo-seat1");
        var started = await orchestrator.StartAsync(Profiles.Seat("winduo-seat1"));
        int oldStreamingPid = started.StreamingHostProcessId!.Value;

        // Restart streaming host -> old PID is stopped and its compensation MUST be removed.
        var restarted = await orchestrator.RestartStreamingHostAsync(seat, "crash recovery");
        int newStreamingPid = restarted.StreamingHostProcessId!.Value;
        Assert.NotEqual(oldStreamingPid, newStreamingPid);

        // Clear attempt log and simulate another process reusing the old PID before StopAsync.
        _processes.StopAttempted.Clear();
        _processes.SimulatePidReuse(oldStreamingPid, "unrelated.exe", newWindowsSessionId: 1);

        await orchestrator.StopAsync(seat);

        // StopAsync must stop the NEW streaming PID and NEVER even attempt to stop the OLD PID.
        Assert.Contains(newStreamingPid, _processes.StopAttempted);
        Assert.DoesNotContain(oldStreamingPid, _processes.StopAttempted);
        Assert.True(await _processes.IsRunningAsync(oldStreamingPid));
    }

    [Fact]
    public async Task ManualStop_DuringWatchdogCycle_LeavesSessionStopped()
    {
        var (orchestrator, watchdog) = CreateHarness();
        var seat = InstanceName.Parse("winduo-seat1");
        var started = await orchestrator.StartAsync(Profiles.Seat("winduo-seat1"));

        // Simulate a streaming host crash so the watchdog WOULD restart it if not stopped manually.
        _processes.Crash(started.StreamingHostProcessId!.Value);

        var probeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowProbeFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _gpu.BeforeSampleAsync = async (_, _) =>
        {
            probeEntered.TrySetResult();
            await allowProbeFinish.Task;
        };

        // Start watchdog cycle; pause mid-probe.
        Task<WatchdogCycleSummary> watchdogTask = watchdog.RunCycleAsync();
        await probeEntered.Task;

        // User requests manual 'stop' while watchdog is mid-cycle.
        await orchestrator.StopAsync(seat);
        Assert.Equal(SessionState.Stopped, orchestrator.GetSession(seat)!.State);

        // Let watchdog finish its cycle; it must re-evaluate under the lock and abort without restarting.
        allowProbeFinish.TrySetResult();
        var summary = await watchdogTask;

        Assert.Single(summary.Sessions);
        Assert.Equal("aborted-state-changed", summary.Sessions[0].ActionTaken);
        Assert.Equal(SessionState.Stopped, orchestrator.GetSession(seat)!.State);
        Assert.Empty(_processes.Running);
    }

    [Fact]
    public async Task IdleGpuRecycleLimit_StopsInfiniteRecycleLoopWithoutClient()
    {
        var policy = new WatchdogPolicyOptions(
            IdleGpuReleaseTimeout: TimeSpan.FromSeconds(10),
            IdleGpuRearmDelay: TimeSpan.FromSeconds(2),
            MaxIdleGpuRecyclesWithoutClient: 1);
        var (orchestrator, watchdog) = CreateHarness(policy);
        await orchestrator.StartAsync(Profiles.Seat("winduo-seat1"));

        // Client connects then disconnects while GPU stays permanently stuck allocated.
        _gpu.ClientConnected = true;
        _gpu.EncoderSessionActive = true;
        await watchdog.RunCycleAsync();

        _gpu.ClientConnected = false;
        await watchdog.RunCycleAsync();

        // Recycle 1: releases idle GPU.
        _time.Advance(TimeSpan.FromSeconds(10));
        var release1 = await watchdog.RunCycleAsync();
        Assert.StartsWith("released-idle-gpu:", release1.Sessions[0].ActionTaken, StringComparison.Ordinal);

        // Rearm after 2s cooldown.
        _time.Advance(TimeSpan.FromSeconds(2));
        var rearm1 = await watchdog.RunCycleAsync();
        Assert.Equal("rearmed-streaming-host", rearm1.Sessions[0].ActionTaken);

        // Simulate broken driver where fresh idle Sunshine still leaks GPU with no client connecting.
        _gpu.EncoderSessionActive = true;
        _time.Advance(TimeSpan.FromSeconds(10));
        var limitCycle = await watchdog.RunCycleAsync();
        Assert.Equal("idle-gpu-recycle-limit-faulted", limitCycle.Sessions[0].ActionTaken);
        Assert.Equal(SessionState.Faulted, orchestrator.GetSession(InstanceName.Parse("winduo-seat1"))!.State);
    }

    [Fact]
    public async Task PostDisconnect_WhenGpuAlreadyFreed_DoesNotStopStreamingHost()
    {
        var (orchestrator, watchdog) = CreateHarness(new WatchdogPolicyOptions(IdleGpuReleaseTimeout: TimeSpan.FromSeconds(30)));
        var started = await orchestrator.StartAsync(Profiles.Seat("winduo-seat1"));
        int streamingPid = started.StreamingHostProcessId!.Value;

        _gpu.ClientConnected = true;
        await watchdog.RunCycleAsync();

        // Client disconnects AND GPU/encoder released cleanly.
        _gpu.ClientConnected = false;
        _gpu.EncoderSessionActive = false;
        _gpu.AllocatedVramMb = 0;
        _gpu.GpuUtilizationPercent = 0.0;
        await watchdog.RunCycleAsync();

        _time.Advance(TimeSpan.FromMinutes(2));
        var cycle = await watchdog.RunCycleAsync();
        Assert.Equal(SessionHealthStatus.Healthy, cycle.Sessions[0].HealthStatus);
        Assert.True(await _processes.IsRunningAsync(streamingPid));
        Assert.Empty(_gpu.ReleaseCalls);
    }

    [Fact]
    public async Task UnimplementedOrUnknownGpuTelemetry_NeverInventsFakeLeak_StillDetectsProcessCrash()
    {
        var (orchestrator, watchdog) = CreateHarness(customGpuMonitor: new UnsupportedGpuMonitor());
        var started = await orchestrator.StartAsync(Profiles.Seat("winduo-seat1"));
        int streamingPid = started.StreamingHostProcessId!.Value;

        // First cycle: GPU probe throws PlatformNotSupportedException -> honest UnknownTelemetry, no kill.
        var cycle1 = await watchdog.RunCycleAsync();
        Assert.Equal(SessionHealthStatus.UnknownTelemetry, cycle1.Sessions[0].HealthStatus);
        Assert.Equal("none", cycle1.Sessions[0].ActionTaken);
        Assert.True(await _processes.IsRunningAsync(streamingPid));

        // Even after 10 minutes, unknown telemetry NEVER fabricates a GPU leak.
        _time.Advance(TimeSpan.FromMinutes(10));
        var cycle2 = await watchdog.RunCycleAsync();
        Assert.Equal(SessionHealthStatus.UnknownTelemetry, cycle2.Sessions[0].HealthStatus);
        Assert.True(await _processes.IsRunningAsync(streamingPid));

        // Real process crash is still detected and recovered!
        _processes.Crash(streamingPid);
        var cycle3 = await watchdog.RunCycleAsync();
        Assert.Equal(WatchdogRecommendedAction.RestartStreamingHost, cycle3.Sessions[0].RecommendedAction);
        Assert.Equal("restarted-streaming-host", cycle3.Sessions[0].ActionTaken);

        var updated = orchestrator.GetSession(InstanceName.Parse("winduo-seat1"))!;
        Assert.NotNull(updated.StreamingHostProcessId);
        Assert.NotEqual(streamingPid, updated.StreamingHostProcessId);
        Assert.True(await _processes.IsRunningAsync(updated.StreamingHostProcessId.Value));
    }

    [Fact]
    public async Task StreamingHostCrash_RestartsOnlyStreamingHost_KeepsWindowsSessionAlive()
    {
        var (orchestrator, watchdog) = CreateHarness();
        var started = await orchestrator.StartAsync(Profiles.Seat("winduo-seat1"));
        int originalSessionId = started.WindowsSessionId!.Value;
        int originalStreamingPid = started.StreamingHostProcessId!.Value;

        _processes.Crash(originalStreamingPid);

        var cycle = await watchdog.RunCycleAsync();
        Assert.Equal(SessionHealthStatus.AbandonedOrCrashed, cycle.Sessions[0].HealthStatus);
        Assert.Equal("restarted-streaming-host", cycle.Sessions[0].ActionTaken);

        var after = orchestrator.GetSession(InstanceName.Parse("winduo-seat1"))!;
        Assert.Equal(SessionState.Running, after.State);
        Assert.Equal(originalSessionId, after.WindowsSessionId);
        Assert.NotEqual(originalStreamingPid, after.StreamingHostProcessId);
        Assert.Empty(_platform.LoggedOff);
    }

    [Fact]
    public async Task RdpClientCrash_TriggersFullSessionRecovery_AndStopsAtMaxRetries()
    {
        var policy = new WatchdogPolicyOptions(
            IdleGpuReleaseTimeout: TimeSpan.FromSeconds(30),
            MaxConsecutiveRecoveries: 2,
            InitialRecoveryBackoff: TimeSpan.FromSeconds(5));
        var (orchestrator, watchdog) = CreateHarness(policy);
        var started = await orchestrator.StartAsync(Profiles.Seat("winduo-seat1"));

        // Crash 1 -> full recovery succeeds.
        _processes.Crash(started.RdpClientProcessId!.Value);
        var c1 = await watchdog.RunCycleAsync();
        Assert.Equal("recovered-full-session", c1.Sessions[0].ActionTaken);

        // Crash 2 immediately -> held by backoff.
        var after1 = orchestrator.GetSession(InstanceName.Parse("winduo-seat1"))!;
        _processes.Crash(after1.RdpClientProcessId!.Value);
        var c2 = await watchdog.RunCycleAsync();
        Assert.Equal("backoff-wait", c2.Sessions[0].ActionTaken);

        // Advance past 5s backoff -> full recovery attempt 2 succeeds.
        _time.Advance(TimeSpan.FromSeconds(5));
        var c3 = await watchdog.RunCycleAsync();
        Assert.Equal("recovered-full-session", c3.Sessions[0].ActionTaken);

        // Crash 3 after backoff -> MaxConsecutiveRecoveries (2) exhausted -> marked Faulted.
        var after2 = orchestrator.GetSession(InstanceName.Parse("winduo-seat1"))!;
        _processes.Crash(after2.RdpClientProcessId!.Value);
        _time.Advance(TimeSpan.FromSeconds(30));
        var c4 = await watchdog.RunCycleAsync();
        Assert.Equal("marked-faulted", c4.Sessions[0].ActionTaken);
        Assert.Equal(SessionState.Faulted, orchestrator.GetSession(InstanceName.Parse("winduo-seat1"))!.State);
    }

    [Fact]
    public async Task CaptureStalledOrBlackFrame_RestartsStreamingHost()
    {
        var (orchestrator, watchdog) = CreateHarness();
        var started = await orchestrator.StartAsync(Profiles.Seat("winduo-seat1"));
        int oldPid = started.StreamingHostProcessId!.Value;

        _gpu.CaptureStalledOrBlackFrame = true;
        var cycle = await watchdog.RunCycleAsync();
        Assert.Equal(SessionHealthStatus.Degraded, cycle.Sessions[0].HealthStatus);
        Assert.Equal("restarted-streaming-host", cycle.Sessions[0].ActionTaken);

        var after = orchestrator.GetSession(InstanceName.Parse("winduo-seat1"))!;
        Assert.NotEqual(oldPid, after.StreamingHostProcessId);
    }

    [Fact]
    public async Task DesktopLockedAndSecureDesktop_PauseCaptureAndResumeWithoutRestartLoop_Regression101()
    {
        var probe = new FakeSecureDesktopProbe();
        var (orchestrator, watchdog) = CreateHarness(secureDesktopProbe: probe);
        var seat = InstanceName.Parse("winduo-seat1");
        var started = await orchestrator.StartAsync(Profiles.Seat("winduo-seat1"));
        int originalStreamingPid = started.StreamingHostProcessId!.Value;
        int originalRdpPid = started.RdpClientProcessId!.Value;

        // V-REG-101B: Lock screen detected via ISecureDesktopProbe even while WTS reports Active.
        probe.Kind = SecureDesktopKind.Locked;
        var c1 = await watchdog.RunCycleAsync();
        Assert.Equal(SessionHealthStatus.HeldForDesktopLock, c1.Sessions[0].HealthStatus);
        Assert.Equal("held-desktop-lock", c1.Sessions[0].ActionTaken);
        Assert.False(await _processes.IsRunningAsync(originalStreamingPid));
        Assert.True(await _processes.IsRunningAsync(originalRdpPid));
        Assert.Equal(0, watchdog.RecoveryState.GetSnapshot("winduo-seat1")!.ConsecutiveRecoveries);

        // Repeated cycles while locked must stay held without entering a restart loop.
        var c2 = await watchdog.RunCycleAsync();
        Assert.Equal("held-desktop-lock", c2.Sessions[0].ActionTaken);
        Assert.Equal(0, watchdog.RecoveryState.GetSnapshot("winduo-seat1")!.ConsecutiveRecoveries);
        Assert.Empty(_platform.LoggedOff);

        // Desktop unlocked -> automatically resumes streaming capture and returns to Running.
        probe.Kind = SecureDesktopKind.DefaultDesktop;
        var c3 = await watchdog.RunCycleAsync();
        Assert.Equal(WatchdogRecommendedAction.ResumeAfterDesktopHold, c3.Sessions[0].RecommendedAction);
        Assert.Equal("resumed-after-desktop-hold", c3.Sessions[0].ActionTaken);

        var resumed = orchestrator.GetSession(seat)!;
        Assert.Equal(SessionState.Running, resumed.State);
        Assert.NotNull(resumed.StreamingHostProcessId);
        Assert.NotEqual(originalStreamingPid, resumed.StreamingHostProcessId);
        Assert.True(await _processes.IsRunningAsync(resumed.StreamingHostProcessId.Value));

        // V-REG-101A: UAC Secure Desktop detected -> pauses capture cleanly without bypassing UAC, then resumes.
        int resumedPid = resumed.StreamingHostProcessId.Value;
        probe.Kind = SecureDesktopKind.SecureDesktopUac;
        var c4 = await watchdog.RunCycleAsync();
        Assert.Equal(SessionHealthStatus.HeldForSecureDesktop, c4.Sessions[0].HealthStatus);
        Assert.Equal("paused-secure-desktop", c4.Sessions[0].ActionTaken);
        Assert.False(await _processes.IsRunningAsync(resumedPid));
        Assert.True(await _processes.IsRunningAsync(originalRdpPid));
        Assert.Equal(0, watchdog.RecoveryState.GetSnapshot("winduo-seat1")!.ConsecutiveRecoveries);

        // UAC dismissed -> automatically resumes capture.
        probe.Kind = SecureDesktopKind.DefaultDesktop;
        var c5 = await watchdog.RunCycleAsync();
        Assert.Equal("resumed-after-desktop-hold", c5.Sessions[0].ActionTaken);
        Assert.Equal(SessionState.Running, orchestrator.GetSession(seat)!.State);
        Assert.Empty(_platform.LoggedOff);
    }

    private sealed class FakeSecureDesktopProbe : ISecureDesktopProbe
    {
        public SecureDesktopProbeStatus Status { get; set; } = SecureDesktopProbeStatus.Available;
        public SecureDesktopKind Kind { get; set; } = SecureDesktopKind.DefaultDesktop;

        public Task<SecureDesktopObservation> ProbeSessionAsync(
            int windowsSessionId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new SecureDesktopObservation(windowsSessionId, Status, Kind));
    }

    [Fact]
    public async Task DpiDrift_NormalizesWhenSupported_AndWarnsOnceWhenNotImplemented_Regression154()
    {
        var (orchestrator, watchdog) = CreateHarness();
        var started = await orchestrator.StartAsync(Profiles.Seat("winduo-seat1"));
        int sid = started.WindowsSessionId!.Value;

        // Case A: platform supports DPI normalization -> drifts to 150%, watchdog normalizes back to 100%.
        _platform.DpiBySession[sid] = 150;
        _platform.NormalizationOutcome = DpiNormalizationOutcome.Applied;
        var c1 = await watchdog.RunCycleAsync();
        Assert.Equal(WatchdogRecommendedAction.NormalizeDpi, c1.Sessions[0].RecommendedAction);
        Assert.Equal("dpi-normalized", c1.Sessions[0].ActionTaken);
        Assert.Equal(100, _platform.DpiBySession[sid]);

        // Case B: platform returns NotImplemented -> logs warning once without infinite log spam.
        _platform.DpiBySession[sid] = 200;
        _platform.NormalizationOutcome = DpiNormalizationOutcome.NotImplemented;
        var c2 = await watchdog.RunCycleAsync();
        Assert.Equal("dpi-notimplemented", c2.Sessions[0].ActionTaken);

        int warningsBefore = _journal.Snapshot("winduo-seat1").Count(e => e.Level == SessionEventLevel.Warning);
        var c3 = await watchdog.RunCycleAsync();
        Assert.Equal("dpi-notimplemented", c3.Sessions[0].ActionTaken);
        int warningsAfter = _journal.Snapshot("winduo-seat1").Count(e => e.Level == SessionEventLevel.Warning);
        Assert.Equal(warningsBefore, warningsAfter);
    }
}
