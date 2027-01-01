using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;
using WinDuo.Core.Services;
using WinDuo.TestDoubles;
using Xunit;

namespace WinDuo.Core.Tests;

public sealed class MultiRdpPreflightTests
{
    private sealed class StubHostProbe(MultiRdpStatus? status) : IHostProbe
    {
        public Task<HostCapabilities> ProbeAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new HostCapabilities(
                OperatingSystem: "Microsoft Windows 11 Pro",
                OsVersion: "10.0.26100.0",
                IsWindows: true,
                IsElevated: true,
                LogicalProcessorCount: 16,
                Gpus: null,
                Displays: null,
                AudioEndpoints: null,
                MultiRdp: status,
                UacPolicy: null,
                AntiCheatComponents: null));

        public Task<bool> IsPortAvailableAsync(string bindAddress, int port, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<bool> FileExistsAsync(string path, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    [Fact]
    public void Evaluate_AllPrerequisitesHealthy_AllowsWithoutWarning()
    {
        var status = new MultiRdpStatus(
            RdpEnabled: true,
            TermServiceRunning: true,
            TermWrapInstalled: true,
            TermWrapOffsetMatched: true,
            Details: "OK",
            SingleSessionPerUserDisabled: true);

        var decision = MultiRdpPreflightPolicy.Evaluate(status);

        Assert.True(decision.Allowed);
        Assert.Null(decision.Warning);
    }

    [Fact]
    public void Evaluate_BlocksWhenMultiRdpMissingOrIncompatible()
    {
        Assert.False(MultiRdpPreflightPolicy.Evaluate(null).Allowed);

        var rdpDisabled = new MultiRdpStatus(false, true, true, true, null, true);
        Assert.False(MultiRdpPreflightPolicy.Evaluate(rdpDisabled).Allowed);

        var serviceStopped = new MultiRdpStatus(true, false, true, true, null, true);
        Assert.False(MultiRdpPreflightPolicy.Evaluate(serviceStopped).Allowed);

        var serviceUnknown = new MultiRdpStatus(true, null, true, true, null, true);
        Assert.False(MultiRdpPreflightPolicy.Evaluate(serviceUnknown).Allowed);

        var termWrapMissing = new MultiRdpStatus(true, true, false, null, null, true);
        var missingDecision = MultiRdpPreflightPolicy.Evaluate(termWrapMissing);
        Assert.False(missingDecision.Allowed);
        Assert.Contains("install-termwrap.ps1", missingDecision.Message, StringComparison.OrdinalIgnoreCase);

        var singleSessionEnabled = new MultiRdpStatus(true, true, true, true, null, SingleSessionPerUserDisabled: false);
        var singleDecision = MultiRdpPreflightPolicy.Evaluate(singleSessionEnabled);
        Assert.False(singleDecision.Allowed);
        Assert.Contains("fSingleSessionPerUser", singleDecision.Message, StringComparison.Ordinal);

        var offsetMismatch = new MultiRdpStatus(true, true, true, TermWrapOffsetMatched: false, null, true);
        var mismatchDecision = MultiRdpPreflightPolicy.Evaluate(offsetMismatch);
        Assert.False(mismatchDecision.Allowed);
        Assert.Contains("Windows Update", mismatchDecision.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("rollback-termwrap.ps1", mismatchDecision.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Evaluate_UnknownOffsetOrSingleSession_AllowsWithWarning()
    {
        var unknownOffset = new MultiRdpStatus(true, true, true, TermWrapOffsetMatched: null, null, SingleSessionPerUserDisabled: true);
        var decision = MultiRdpPreflightPolicy.Evaluate(unknownOffset);

        Assert.True(decision.Allowed);
        Assert.NotNull(decision.Warning);
        Assert.Contains("Event Log", decision.Warning, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Orchestrator_BlocksStartWhenTermWrapUnavailable_WithoutStartingProcessesOrAllocatingPorts()
    {
        var ports = new PortAllocator();
        var platform = new FakeSessionPlatform();
        var processes = new FakeProcessRunner();
        var journal = new SessionEventJournal();
        var probe = new StubHostProbe(new MultiRdpStatus(
            RdpEnabled: true,
            TermServiceRunning: true,
            TermWrapInstalled: false,
            TermWrapOffsetMatched: null,
            Details: null,
            SingleSessionPerUserDisabled: true));

        var orchestrator = new SessionOrchestrator(
            ports,
            platform,
            processes,
            new FakeRdpAdapter(),
            new FakeStreamingHost(),
            new FakeCredentialStore(),
            new OrchestratorOptions("wfreerdp.exe", Path.GetTempPath(), TimeSpan.FromSeconds(1)),
            journal,
            hostProbe: probe);

        var ex = await Assert.ThrowsAsync<SessionStartException>(() => orchestrator.StartAsync(Profiles.Seat()));

        Assert.Contains("TermWrap", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(processes.Started);
        Assert.Empty(orchestrator.ListSessions());
    }

    [Fact]
    public async Task Orchestrator_AllowsStartWithWarning_WhenTermWrapOffsetUnknown()
    {
        var ports = new PortAllocator();
        var platform = new FakeSessionPlatform();
        var processes = new FakeProcessRunner();
        var journal = new SessionEventJournal();
        var probe = new StubHostProbe(new MultiRdpStatus(
            RdpEnabled: true,
            TermServiceRunning: true,
            TermWrapInstalled: true,
            TermWrapOffsetMatched: null,
            Details: null,
            SingleSessionPerUserDisabled: true));

        var orchestrator = new SessionOrchestrator(
            ports,
            platform,
            processes,
            new FakeRdpAdapter(),
            new FakeStreamingHost(),
            new FakeCredentialStore(),
            new OrchestratorOptions("wfreerdp.exe", Path.GetTempPath(), TimeSpan.FromSeconds(1)),
            journal,
            hostProbe: probe);

        var info = await orchestrator.StartAsync(Profiles.Seat());

        Assert.Equal(SessionState.Running, info.State);
        Assert.Contains(journal.Snapshot("winduo-seat1"), e =>
            e.Level == SessionEventLevel.Warning &&
            e.Message.Contains("offset", StringComparison.OrdinalIgnoreCase));
    }
}
