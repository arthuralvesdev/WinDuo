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
        IGpuMonitor? customGpuMonitor = null)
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
            _time);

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

        // 5. Subsequent cycle does not treat intentionally suspended streaming host as a crash.
        _time.Advance(TimeSpan.FromSeconds(5));
        var cycle5 = await watchdog.RunCycleAsync();
        Assert.Equal(SessionHealthStatus.Healthy, cycle5.Sessions[0].HealthStatus);
        Assert.Equal("none", cycle5.Sessions[0].ActionTaken);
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
    public async Task DesktopLockedAndSecureDesktop_HoldCleanlyWithoutRestartLoop_Regression101()
    {
        var (orchestrator, watchdog) = CreateHarness();
        var started = await orchestrator.StartAsync(Profiles.Seat("winduo-seat1"));
        int originalStreamingPid = started.StreamingHostProcessId!.Value;

        // Locked desktop (#101): hold recovery, do NOT kill or restart streaming host.
        _platform.DesktopAccess = DesktopAccessState.Locked;
        var c1 = await watchdog.RunCycleAsync();
        Assert.Equal(SessionHealthStatus.HeldForDesktopLock, c1.Sessions[0].HealthStatus);
        Assert.Equal("held-desktop-lock", c1.Sessions[0].ActionTaken);
        Assert.True(await _processes.IsRunningAsync(originalStreamingPid));

        // UAC Secure Desktop (#101): pause cleanly, never bypass UAC.
        _platform.DesktopAccess = DesktopAccessState.SecureDesktopUac;
        var c2 = await watchdog.RunCycleAsync();
        Assert.Equal(SessionHealthStatus.HeldForSecureDesktop, c2.Sessions[0].HealthStatus);
        Assert.Equal("paused-secure-desktop", c2.Sessions[0].ActionTaken);
        Assert.True(await _processes.IsRunningAsync(originalStreamingPid));

        // Desktop unlocked -> resumes Healthy and returns session to Running.
        _platform.DesktopAccess = DesktopAccessState.Accessible;
        var c3 = await watchdog.RunCycleAsync();
        Assert.Equal(SessionHealthStatus.Healthy, c3.Sessions[0].HealthStatus);
        Assert.Equal(SessionState.Running, orchestrator.GetSession(InstanceName.Parse("winduo-seat1"))!.State);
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
