using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;
using WinDuo.Core.Services;
using WinDuo.TestDoubles;
using Xunit;

namespace WinDuo.Core.Tests;

public sealed class SessionOrchestratorTests
{
    private readonly FakeSessionPlatform _platform = new();
    private readonly FakeProcessRunner _processes = new();
    private readonly FakeCredentialStore _credentials = new();
    private readonly PortAllocator _ports = new();
    private readonly SessionEventJournal _journal = new();

    private SessionOrchestrator Create(IWindowsAccountManager? accountManager = null, params ISessionLifecycleHook[] hooks) => new(
        _ports, _platform, _processes, new FakeRdpAdapter(), new FakeStreamingHost(), _credentials,
        new OrchestratorOptions("wfreerdp.exe", "/cfg", TimeSpan.FromSeconds(1)), _journal, new ManualTimeProvider(), hooks, accountManager);

    private SessionOrchestrator Create(params ISessionLifecycleHook[] hooks) => Create(null, hooks);

    [Fact]
    public async Task Start_HappyPath_RunsRdpThenSunshineInSession()
    {
        var orch = Create();
        var info = await orch.StartAsync(Profiles.Seat());

        Assert.Equal(SessionState.Running, info.State);
        Assert.Equal("127.0.0.2", info.Network!.LoopbackAddress);
        Assert.Equal(2, _processes.Started.Count);
        Assert.Equal(0, _processes.Started[0].TargetWindowsSessionId);
        Assert.Equal(info.WindowsSessionId, _processes.Started[1].TargetWindowsSessionId);
        Assert.Equal(100, info.ActiveDpiScalePercent);
    }

    [Fact]
    public async Task Start_PasswordNeverOnCommandLine()
    {
        var orch = Create();
        await orch.StartAsync(Profiles.Seat());
        string pw = _credentials.Passwords["winduo-seat1"];
        Assert.All(_processes.Started, s => Assert.DoesNotContain(s.Arguments, a => a.Contains(pw, StringComparison.Ordinal)));
        Assert.DoesNotContain(pw, _processes.Started[0].ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Start_OnUnsupportedOs_Throws()
    {
        _platform.IsSupportedOnCurrentOs = false;
        await Assert.ThrowsAsync<PlatformNotSupportedException>(() => Create().StartAsync(Profiles.Seat()));
        Assert.Empty(_processes.Started);
    }

    [Fact]
    public async Task Start_Twice_Throws()
    {
        var orch = Create();
        await orch.StartAsync(Profiles.Seat());
        await Assert.ThrowsAsync<InvalidOperationException>(() => orch.StartAsync(Profiles.Seat()));
    }

    [Fact]
    public async Task Start_StreamingHostFails_RollsBackEverything()
    {
        _processes.FailWhen = s => s.ExecutablePath == "sunshine.exe";
        var orch = Create();

        await Assert.ThrowsAsync<SessionStartException>(() => orch.StartAsync(Profiles.Seat()));

        Assert.Empty(_processes.Running);
        Assert.Single(_platform.LoggedOff);
        Assert.Empty(_ports.GetAllAllocations());
        var info = orch.GetSession(InstanceName.Parse("winduo-seat1"))!;
        Assert.Equal(SessionState.Faulted, info.State);
        Assert.Contains("Sunshine", info.LastError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Start_SessionNeverAppears_StopsRdpClientAndReleasesPorts()
    {
        _platform.FailEnsureSession = true;
        var orch = Create();
        await Assert.ThrowsAsync<SessionStartException>(() => orch.StartAsync(Profiles.Seat()));
        Assert.Empty(_processes.Running);
        Assert.Empty(_ports.GetAllAllocations());
    }

    [Theory]
    [InlineData(DesktopAccessState.Locked)]
    [InlineData(DesktopAccessState.AccessDenied)]
    [InlineData(DesktopAccessState.SecureDesktopUac)]
    public async Task Uac101_StartOnInaccessibleDesktop_FailsWithGuidanceAndNoStreamingHost(DesktopAccessState state)
    {
        _platform.DesktopAccess = state;
        var orch = Create();
        var ex = await Assert.ThrowsAsync<SessionStartException>(() => orch.StartAsync(Profiles.Seat()));
        Assert.False(string.IsNullOrWhiteSpace(ex.Message));
        Assert.DoesNotContain(_processes.Started, s => s.ExecutablePath == "sunshine.exe");
        Assert.Empty(_processes.Running);
    }

    [Fact]
    public async Task Uac101_MediumIntegrityAgentWithoutElevatedWindow_StartsNormally()
    {
        _platform.AgentIntegrity = SessionIntegrityLevel.MediumUser;
        var orch = Create();
        var info = await orch.StartAsync(Profiles.Seat());
        Assert.Equal(SessionState.Running, info.State);
        Assert.DoesNotContain(_journal.Snapshot(), e => e.Level == SessionEventLevel.Warning);
    }

    [Fact]
    public async Task Dpi154_SessionAt200_IsNormalizedBeforeStreaming()
    {
        _platform.InitialDpi = 200;
        var orch = Create();
        var info = await orch.StartAsync(Profiles.Seat());
        Assert.Single(_platform.Normalizations);
        Assert.Equal(100, info.ActiveDpiScalePercent);
    }

    [Fact]
    public async Task Dpi154_NormalizationDoesNotStick_WarnsButRuns()
    {
        _platform.InitialDpi = 150;
        _platform.DpiNormalizationSticks = false;
        var orch = Create();
        var info = await orch.StartAsync(Profiles.Seat());
        Assert.Equal(SessionState.Running, info.State);
        Assert.Equal(150, info.ActiveDpiScalePercent);
        Assert.Contains(_journal.Snapshot(), e => e.Message.Contains("#154", StringComparison.Ordinal) && e.Level == SessionEventLevel.Warning);
    }

    [Fact]
    public async Task Stop_ReleasesEverythingInReverseOrder()
    {
        var orch = Create();
        var info = await orch.StartAsync(Profiles.Seat());
        await orch.StopAsync(InstanceName.Parse("winduo-seat1"));

        Assert.Equal(info.StreamingHostProcessId, _processes.Stopped[0]);
        Assert.Equal(info.RdpClientProcessId, _processes.Stopped[1]);
        Assert.Single(_platform.LoggedOff);
        Assert.Empty(_ports.GetAllAllocations());
        Assert.Equal(SessionState.Stopped, orch.GetSession(InstanceName.Parse("winduo-seat1"))!.State);
    }

    [Fact]
    public async Task Restart_FromFaulted_Works()
    {
        _processes.FailWhen = s => s.ExecutablePath == "sunshine.exe";
        var orch = Create();
        await Assert.ThrowsAsync<SessionStartException>(() => orch.StartAsync(Profiles.Seat()));
        _processes.FailWhen = null;
        var info = await orch.RestartAsync(InstanceName.Parse("winduo-seat1"));
        Assert.Equal(SessionState.Running, info.State);
    }

    [Fact]
    public async Task TwoInstances_GetDistinctSessionsAndPorts()
    {
        var orch = Create();
        var a = await orch.StartAsync(Profiles.Seat("winduo-a"));
        var b = await orch.StartAsync(Profiles.Seat("winduo-b"));
        Assert.NotEqual(a.WindowsSessionId, b.WindowsSessionId);
        Assert.NotEqual(a.Network!.SunshineBasePort, b.Network!.SunshineBasePort);
        Assert.Equal(2, orch.ListSessions().Count);
    }

    [Fact]
    public async Task Hooks_RunAfterStreamingAndUndoOnStop()
    {
        var hook = new RecordingHook();
        var orch = Create(hook);
        await orch.StartAsync(Profiles.Seat());
        await orch.StopAsync(InstanceName.Parse("winduo-seat1"));
        Assert.Equal(["start", "stop"], hook.Calls);
    }

    [Fact]
    public async Task HookFailure_RollsBack()
    {
        var hook = new RecordingHook { Fail = true };
        var orch = Create(hook);
        await Assert.ThrowsAsync<SessionStartException>(() => orch.StartAsync(Profiles.Seat()));
        Assert.Empty(_processes.Running);
    }

    [Fact]
    public async Task Dpi154_UnknownDpi_LeavesActiveDpiNullAndLogsWarning()
    {
        _platform.InitialDpi = null;
        var orch = Create();
        var info = await orch.StartAsync(Profiles.Seat());

        Assert.Null(info.ActiveDpiScalePercent);
        Assert.Empty(_platform.Normalizations);
        Assert.Contains(_journal.Snapshot(), e => e.Level == SessionEventLevel.Warning && e.Message.Contains("unknown/unreadable", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Dpi154_NormalizationNotImplemented_LogsWarningAndKeepsObservedDpi()
    {
        _platform.InitialDpi = 200;
        _platform.NormalizationOutcome = WinDuo.Core.Abstractions.DpiNormalizationOutcome.NotImplemented;
        var orch = Create();
        var info = await orch.StartAsync(Profiles.Seat());

        Assert.Equal(200, info.ActiveDpiScalePercent);
        Assert.Contains(_journal.Snapshot(), e => e.Level == SessionEventLevel.Warning && e.Message.Contains("not implemented", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AccountManager_RefusesForeignAccount_AbortsStartAndRollsBack()
    {
        var accounts = new FakeWindowsAccountManager { RefuseAccount = _ => true };
        var orch = Create(accountManager: accounts);

        await Assert.ThrowsAsync<SessionStartException>(() => orch.StartAsync(Profiles.Seat()));
        Assert.Empty(_processes.Started);
        Assert.Empty(_ports.GetAllAllocations());
    }

    [Fact]
    public async Task CpuAffinity_AppliedToStreamingHost()
    {
        var orch = Create();
        var profile = Profiles.Seat() with { CpuAffinity = new CpuAffinitySpec(true, 0b1111) };
        await orch.StartAsync(profile);
        Assert.Equal(0b1111, _processes.Started[1].ProcessorAffinityMask);
    }

    private sealed class RecordingHook : ISessionLifecycleHook
    {
        public List<string> Calls { get; } = [];
        public bool Fail { get; init; }
        public string Name => "recording";

        public Task OnSessionStartedAsync(SessionHookContext context, CancellationToken cancellationToken)
        {
            if (Fail)
            {
                throw new InvalidOperationException("hook failed");
            }

            Calls.Add("start");
            return Task.CompletedTask;
        }

        public Task OnSessionStoppingAsync(SessionHookContext context, CancellationToken cancellationToken)
        {
            Calls.Add("stop");
            return Task.CompletedTask;
        }
    }
}
