using System.Collections.Concurrent;
using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;

namespace WinDuo.TestDoubles;

public sealed class ManualTimeProvider(DateTimeOffset? start = null) : TimeProvider
{
    private DateTimeOffset _now = start ?? new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

public sealed class FakeProcessRunner : IProcessRunner
{
    private int _nextPid = 1000;
    private readonly ConcurrentDictionary<int, ManagedProcessSpec> _running = new();

    public List<ManagedProcessSpec> Started { get; } = [];
    public List<int> Stopped { get; } = [];
    public Func<ManagedProcessSpec, bool>? FailWhen { get; set; }

    public IReadOnlyDictionary<int, ManagedProcessSpec> Running => _running;

    public Task<ManagedProcessHandle> StartAsync(ManagedProcessSpec spec, CancellationToken cancellationToken = default)
    {
        if (FailWhen?.Invoke(spec) == true)
        {
            throw new InvalidOperationException($"simulated start failure for {spec.ExecutablePath}");
        }

        int pid = Interlocked.Increment(ref _nextPid);
        lock (Started)
        {
            Started.Add(spec);
        }

        _running[pid] = spec;
        return Task.FromResult(new ManagedProcessHandle(pid, spec.ExecutablePath, DateTimeOffset.UnixEpoch));
    }

    public Task<bool> IsRunningAsync(int processId, CancellationToken cancellationToken = default) => Task.FromResult(_running.ContainsKey(processId));

    public Task StopAsync(int processId, TimeSpan gracefulTimeout, CancellationToken cancellationToken = default)
    {
        _running.TryRemove(processId, out _);
        lock (Stopped)
        {
            Stopped.Add(processId);
        }

        return Task.CompletedTask;
    }

    /// <summary>Simulates an unexpected crash (process disappears without WinDuo stopping it).</summary>
    public void Crash(int processId) => _running.TryRemove(processId, out _);
}

public sealed class FakeSessionPlatform : ISessionPlatform
{
    private int _nextSessionId = 2;

    public bool IsSupportedOnCurrentOs { get; set; } = true;
    public DesktopAccessState DesktopAccess { get; set; } = DesktopAccessState.Accessible;
    public SessionIntegrityLevel AgentIntegrity { get; set; } = SessionIntegrityLevel.SystemService;
    public ConcurrentDictionary<int, int?> DpiBySession { get; } = new();
    public int? InitialDpi { get; set; } = 100;
    public bool DpiNormalizationSticks { get; set; } = true;
    public DpiNormalizationOutcome NormalizationOutcome { get; set; } = DpiNormalizationOutcome.Applied;
    public bool FailEnsureSession { get; set; }
    public TimeSpan EnsureSessionDelay { get; set; } = TimeSpan.Zero;
    public List<int> LoggedOff { get; } = [];
    public List<(int Session, int Dpi)> Normalizations { get; } = [];

    public async Task<WindowsSessionHandle> EnsureSessionAsync(SessionLaunchRequest request, CancellationToken cancellationToken = default)
    {
        if (EnsureSessionDelay > TimeSpan.Zero)
        {
            await Task.Delay(EnsureSessionDelay, cancellationToken);
        }

        if (FailEnsureSession)
        {
            throw new TimeoutException("simulated: Windows session did not appear");
        }

        int id = Interlocked.Increment(ref _nextSessionId);
        DpiBySession[id] = InitialDpi;
        return new WindowsSessionHandle(id, request.Profile.WindowsAccountName, $"C:\\Users\\{request.Profile.WindowsAccountName}", DesktopAccess, AgentIntegrity);
    }

    public Task<DesktopAccessState> QueryDesktopAccessAsync(int windowsSessionId, CancellationToken cancellationToken = default) => Task.FromResult(DesktopAccess);

    public Task<int?> QueryDpiScaleAsync(int windowsSessionId, CancellationToken cancellationToken = default) => Task.FromResult(DpiBySession.GetValueOrDefault(windowsSessionId, InitialDpi));

    public Task<DpiNormalizationResult> NormalizeDpiAsync(int windowsSessionId, int targetDpiScalePercent, CancellationToken cancellationToken = default)
    {
        Normalizations.Add((windowsSessionId, targetDpiScalePercent));
        if (NormalizationOutcome == DpiNormalizationOutcome.Applied && DpiNormalizationSticks)
        {
            DpiBySession[windowsSessionId] = targetDpiScalePercent;
        }

        return Task.FromResult(new DpiNormalizationResult(NormalizationOutcome));
    }

    public Task LogoffSessionAsync(int windowsSessionId, CancellationToken cancellationToken = default)
    {
        LoggedOff.Add(windowsSessionId);
        return Task.CompletedTask;
    }
}

public sealed class FakeCredentialStore : ICredentialStore
{
    public Dictionary<string, string> Passwords { get; } = new(StringComparer.Ordinal);

    public Task<SensitiveString> GetOrCreatePasswordAsync(string accountName, CancellationToken cancellationToken = default)
    {
        if (!Passwords.TryGetValue(accountName, out string? p))
        {
            p = "test-pw-" + accountName;
            Passwords[accountName] = p;
        }

        return Task.FromResult(new SensitiveString(p));
    }

    public Task DeleteAsync(string accountName, CancellationToken cancellationToken = default)
    {
        Passwords.Remove(accountName);
        return Task.CompletedTask;
    }
}

public sealed class FakeRdpAdapter : IRdpClientAdapter
{
    public string DependencyName => "FakeRdp";

    public string LicenseSpdx => "N/A";

    public ManagedProcessSpec BuildHeadlessConnectSpec(SessionProfile profile, NetworkAllocation network, string executablePath, SensitiveString password) =>
        new(executablePath, [$"/v:{network.LoopbackAddress}", $"/u:{profile.WindowsAccountName}"], StandardInput: password, TargetWindowsSessionId: 0);
}

public sealed class FakeStreamingHost : IStreamingHostAdapter
{
    public string DependencyName => "FakeSunshine";

    public string LicenseSpdx => "N/A";

    public Task<ManagedProcessSpec> BuildLaunchSpecAsync(SessionProfile profile, NetworkAllocation network, int windowsSessionId, string configDirectory, CancellationToken cancellationToken = default) =>
        Task.FromResult(new ManagedProcessSpec("sunshine.exe", [Path.Combine(configDirectory, "sunshine.conf")], TargetWindowsSessionId: windowsSessionId));
}

public sealed class FakeAudioSessionRouter : IAudioSessionRouter
{
    public AudioRoutingStatus StatusToReturn { get; set; } = AudioRoutingStatus.Active;
    public List<AudioRoutingPlan> Established { get; } = [];
    public List<AudioRoutingHandle> TornDown { get; } = [];

    public Task<AudioRoutingHandle> EstablishAsync(AudioRoutingPlan plan, CancellationToken cancellationToken = default)
    {
        Established.Add(plan);
        return Task.FromResult(new AudioRoutingHandle($"audio-{Established.Count}", plan, DateTimeOffset.UnixEpoch, StatusToReturn));
    }

    public Task TeardownAsync(AudioRoutingHandle handle, CancellationToken cancellationToken = default)
    {
        TornDown.Add(handle);
        return Task.CompletedTask;
    }
}

public sealed class FakeWindowsAccountManager : IWindowsAccountManager
{
    public List<string> EnsuredAccounts { get; } = [];
    public Func<string, bool>? RefuseAccount { get; set; }

    public Task EnsureManagedAccountAsync(InstanceName instance, SensitiveString password, CancellationToken cancellationToken = default)
    {
        if (RefuseAccount?.Invoke(instance.Value) == true)
        {
            throw new InvalidOperationException($"Refusing foreign account '{instance.Value}'.");
        }

        EnsuredAccounts.Add(instance.Value);
        return Task.CompletedTask;
    }
}

public sealed class FakeProfileIsolationManager : IProfileIsolationManager
{
    public List<IsolatedProfileLayout> Prepared { get; } = [];
    public List<IsolatedProfileLayout> Released { get; } = [];

    public Task<IsolatedProfileLayout> EnsureIsolatedProfileAsync(
        InstanceName instance,
        SessionProfile profile,
        string baseDataDirectory,
        CancellationToken cancellationToken = default)
    {
        var layout = WinDuo.Core.Services.ProfileLayoutBuilder.Build(instance, profile, baseDataDirectory);
        Prepared.Add(layout);
        return Task.FromResult(layout);
    }

    public Task ReleaseIsolatedProfileAsync(IsolatedProfileLayout layout, CancellationToken cancellationToken = default)
    {
        Released.Add(layout);
        return Task.CompletedTask;
    }
}

public sealed class FakeGpuMonitor(TimeProvider? timeProvider = null) : IGpuMonitor
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    public TelemetryProbeStatus ProbeStatus { get; set; } = TelemetryProbeStatus.Available;
    public string? AdapterLuid { get; set; } = "0x00000000-0x00012345";
    public double? GpuUtilizationPercent { get; set; } = 1.0;
    public long? AllocatedVramMb { get; set; } = 64;
    public bool? EncoderSessionActive { get; set; } = false;
    public bool? ClientConnected { get; set; } = true;
    public bool? CaptureStalledOrBlackFrame { get; set; } = false;
    public string? DiagnosticNote { get; set; }
    public Func<SessionRuntimeInfo, GpuSessionTelemetry>? CustomSampler { get; set; }
    public List<SessionRuntimeInfo> SampledSessions { get; } = [];
    public List<SessionRuntimeInfo> ReleaseCalls { get; } = [];

    public Task<GpuSessionTelemetry> SampleSessionAsync(
        SessionRuntimeInfo session,
        CancellationToken cancellationToken = default)
    {
        SampledSessions.Add(session);
        if (CustomSampler is not null)
        {
            return Task.FromResult(CustomSampler(session));
        }

        return Task.FromResult(new GpuSessionTelemetry(
            InstanceName: session.InstanceName,
            WindowsSessionId: session.WindowsSessionId,
            ProbeStatus: ProbeStatus,
            AdapterLuid: AdapterLuid,
            GpuUtilizationPercent: GpuUtilizationPercent,
            AllocatedVramMb: AllocatedVramMb,
            EncoderSessionActive: EncoderSessionActive,
            ClientConnected: ClientConnected,
            CaptureStalledOrBlackFrame: CaptureStalledOrBlackFrame,
            SampledAtUtc: _time.GetUtcNow(),
            DiagnosticNote: DiagnosticNote));
    }

    public Task<GpuResourceReleaseResult> ReleaseOrphanedGpuResourcesAsync(
        SessionRuntimeInfo session,
        CancellationToken cancellationToken = default)
    {
        ReleaseCalls.Add(session);
        if (!WinDuo.Core.Watchdog.WatchdogOwnershipGuard.IsManagedInstanceName(session.InstanceName))
        {
            return Task.FromResult(new GpuResourceReleaseResult(GpuResourceReleaseOutcome.RefusedNotOwned, Note: "Not a WinDuo instance."));
        }

        // Simulate GPU resources actually becoming free once released.
        EncoderSessionActive = false;
        AllocatedVramMb = 0;
        GpuUtilizationPercent = 0.0;
        return Task.FromResult(new GpuResourceReleaseResult(
            GpuResourceReleaseOutcome.Released,
            ReleasedProcessId: session.StreamingHostProcessId,
            Note: "Simulated GPU resource release."));
    }
}

public static class Profiles
{
    public static SessionProfile Seat(string name = "winduo-seat1", int dpi = 100) =>
        new(name, name, DisplayProfile.PoCBaseline with { DpiScalePercent = dpi }, new AudioProfile(), new GpuSelection(), new CpuAffinitySpec());
}
