using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;
using WinDuo.Core.Ipc;
using WinDuo.Core.Services;
using WinDuo.Core.Watchdog;
using WinDuo.Service;
using WinDuo.TestDoubles;
using Xunit;

namespace WinDuo.Service.Tests;

public sealed class ServiceAndIsolationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "winduo-svc-" + Guid.NewGuid().ToString("N"));
    private readonly FakeSessionPlatform _platform = new();
    private readonly FakeProcessRunner _processes = new();
    private readonly FakeCredentialStore _credentials = new();
    private readonly FakeAudioSessionRouter _audio = new();
    private readonly FakeProfileIsolationManager _profiles = new();
    private readonly SessionEventJournal _journal = new();

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private (InstanceManager Manager, JsonConfigurationStore Store) CreateManager()
    {
        var store = new JsonConfigurationStore(Path.Combine(_dir, "winduo.json"));
        var hooks = new ISessionLifecycleHook[]
        {
            new ProfileIsolationHook(_profiles, Path.Combine(_dir, "data"), _journal),
            new AudioSessionHook(_audio, _journal)
        };
        var orchestrator = new SessionOrchestrator(
            new PortAllocator(), _platform, _processes, new FakeRdpAdapter(), new FakeStreamingHost(), _credentials,
            new OrchestratorOptions("wfreerdp.exe", Path.Combine(_dir, "sunshine"), TimeSpan.FromSeconds(1)),
            _journal, new ManualTimeProvider(), hooks);
        return (new InstanceManager(store, orchestrator, _journal), store);
    }

    [Fact]
    public void ProfileLayoutBuilder_BuildsPerInstanceIsolatedSubdirectories()
    {
        var name = InstanceName.Parse("winduo-seat2");
        var layout = ProfileLayoutBuilder.Build(name, Profiles.Seat("winduo-seat2"), _dir);

        Assert.Equal("winduo-seat2", layout.InstanceName);
        Assert.StartsWith(Path.GetFullPath(_dir), layout.RootDirectory, StringComparison.Ordinal);
        Assert.EndsWith("sunshine", layout.SunshineDirectory, StringComparison.Ordinal);
        Assert.EndsWith("steam", layout.SteamDataDirectory, StringComparison.Ordinal);
        Assert.EndsWith("appdata", layout.AppDataDirectory, StringComparison.Ordinal);
        Assert.EndsWith("temp", layout.TempDirectory, StringComparison.Ordinal);
        Assert.EndsWith("logs", layout.LogsDirectory, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InstanceManager_StartAndStop_WiresAudioAndProfileIsolationHooks()
    {
        var (manager, _) = CreateManager();
        var seat = InstanceName.Parse("winduo-seat1");

        var started = await manager.StartInstanceAsync(seat);
        Assert.Equal(SessionState.Running, started.State);
        Assert.Single(_profiles.Prepared);
        Assert.Single(_audio.Established);
        Assert.Equal($"winduo-audio-winduo-seat1-s{started.WindowsSessionId}", _audio.Established[0].SessionEndpointTag);

        await manager.StopInstanceAsync(seat);
        Assert.Single(_audio.TornDown);
        Assert.Single(_profiles.Released);
    }

    [Fact]
    public async Task AudioSessionHook_WhenNotImplemented_LogsWarningInsteadOfFalseSuccess()
    {
        _audio.StatusToReturn = WinDuo.Core.Abstractions.AudioRoutingStatus.NotImplemented;
        var (manager, _) = CreateManager();
        var seat = InstanceName.Parse("winduo-seat1");

        await manager.StartInstanceAsync(seat);
        var logs = _journal.Snapshot(seat.Value);
        Assert.Contains(logs, e => e.Level == SessionEventLevel.Warning && e.Message.Contains("not implemented", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, e => e.Message.Contains("Audio routing established", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AudioSessionHook_WhenRdpNativeRedirect_LogsNativeModeAndTearsDownOnStop()
    {
        _audio.StatusToReturn = WinDuo.Core.Abstractions.AudioRoutingStatus.RdpNativeRedirect;
        var (manager, _) = CreateManager();
        var seat = InstanceName.Parse("winduo-seat1");

        await manager.StartInstanceAsync(seat);
        var logs = _journal.Snapshot(seat.Value);
        Assert.Contains(logs, e => e.Level == SessionEventLevel.Info && e.Message.Contains("/audio-mode:redirect", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, e => e.Level == SessionEventLevel.Warning && e.Message.Contains("not implemented", StringComparison.Ordinal));

        await manager.StopInstanceAsync(seat);
        Assert.Single(_audio.TornDown);
    }

    [Fact]
    public void AudioRoutingPolicy_SelectsRdpNativeByDefaultAndExplicitWasapiWhenOutputDeviceConfigured()
    {
        var defaultPlan = new AudioRoutingPlan("winduo-seat1", 2, IsolatedVirtualSink: true, OutputDeviceId: null, MicrophoneDeviceId: null, "tag-1");
        var explicitPlan = new AudioRoutingPlan("winduo-seat1", 2, IsolatedVirtualSink: true, OutputDeviceId: "WASAPI-SINK-1", MicrophoneDeviceId: null, "tag-2");

        Assert.Equal(AudioRoutingMode.RdpNativeRedirect, AudioRoutingPolicy.ResolveMode(defaultPlan));
        Assert.Equal(AudioRoutingMode.ExplicitWasapiSink, AudioRoutingPolicy.ResolveMode(explicitPlan));
    }

    [Fact]
    public async Task InstanceManager_AddAndRemoveProfiles_EnforcesRules()
    {
        var (manager, _) = CreateManager();
        var seat2 = InstanceName.Parse("winduo-seat2");

        await manager.AddProfileAsync(Profiles.Seat("winduo-seat2"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.AddProfileAsync(Profiles.Seat("winduo-seat2")));

        var all = await manager.ListInstancesAsync();
        Assert.Equal(2, all.Count);

        await manager.StartInstanceAsync(seat2);
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.RemoveProfileAsync(seat2));

        await manager.StopInstanceAsync(seat2);
        Assert.True(await manager.RemoveProfileAsync(seat2));
        Assert.False(await manager.RemoveProfileAsync(seat2));
    }

    [Fact]
    public async Task InstanceManager_Recover_RestartsActiveSession()
    {
        var (manager, _) = CreateManager();
        var seat = InstanceName.Parse("winduo-seat1");

        var first = await manager.StartInstanceAsync(seat);
        var recovered = await manager.RecoverInstanceAsync(seat);

        Assert.Equal(SessionState.Running, recovered.State);
        Assert.NotEqual(first.WindowsSessionId, recovered.WindowsSessionId);
    }

    [Fact]
    public async Task Worker_StopAsync_ShutsDownAllActiveSessions()
    {
        var store = new JsonConfigurationStore(Path.Combine(_dir, "winduo.json"));
        var hooks = new ISessionLifecycleHook[]
        {
            new ProfileIsolationHook(_profiles, Path.Combine(_dir, "data"), _journal),
            new AudioSessionHook(_audio, _journal)
        };
        var orchestrator = new SessionOrchestrator(
            new PortAllocator(), _platform, _processes, new FakeRdpAdapter(), new FakeStreamingHost(), _credentials,
            new OrchestratorOptions("wfreerdp.exe", Path.Combine(_dir, "sunshine"), TimeSpan.FromSeconds(1)),
            _journal, new ManualTimeProvider(), hooks);
        var manager = new InstanceManager(store, orchestrator, _journal);
        var watchdog = new GpuWatchdogEngine(orchestrator, _platform, _processes, new FakeGpuMonitor(), _journal);

        await manager.StartInstanceAsync(InstanceName.Parse("winduo-seat1"));

        var ipcServer = new WinDuoIpcServer(
            manager,
            new CrossPlatformPipeServerFactory(),
            new WinDuoIpcServerOptions(PipeName: $"winduo-worker-test-{Guid.NewGuid():N}"));

        using var worker = new WinDuoWorker(manager, store, ipcServer, watchdog, _journal, NullLogger<WinDuoWorker>.Instance);
        await worker.StartAsync(CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);

        var summary = await manager.GetInstanceAsync(InstanceName.Parse("winduo-seat1"));
        Assert.Equal(SessionState.Stopped, summary!.Runtime!.State);
        Assert.Empty(_processes.Running);
    }

    [Fact]
    public async Task ServiceRegistration_OnNonWindows_RefusesToFakeSessionStart()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var services = new ServiceCollection();
        services.AddWinDuoRuntime(WinDuoServiceOptions.CreateDefault(_dir));
        using var provider = services.BuildServiceProvider();

        var manager = provider.GetRequiredService<InstanceManager>();
        await Assert.ThrowsAsync<PlatformNotSupportedException>(() =>
            manager.StartInstanceAsync(InstanceName.Parse("winduo-seat1")));

        var gpuMonitor = provider.GetRequiredService<IGpuMonitor>();
        var dummySession = new SessionRuntimeInfo(
            "winduo-seat1", SessionState.Running, 2, null, 100, 101,
            DesktopAccessState.Accessible, SessionIntegrityLevel.SystemService, 100, false, null, null, null);
        await Assert.ThrowsAsync<PlatformNotSupportedException>(() => gpuMonitor.SampleSessionAsync(dummySession));
        Assert.NotNull(provider.GetRequiredService<GpuWatchdogEngine>());
    }
}
