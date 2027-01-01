using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;
using WinDuo.Core.Services;
using WinDuo.Integrations.Controllers;
using Xunit;

namespace WinDuo.Controllers.Tests;

/// <summary>
/// Unit tests for #7 (per-session controller ownership, conflict prevention, reconnect without session restart)
/// and V-REG-162 (controller leak audit).
/// </summary>
public sealed class ControllerOwnershipTests
{
    private readonly FakeControllerBackend _backend = new();
    private readonly SessionEventJournal _journal = new();
    private readonly ControllerOwnershipManager _manager;

    public ControllerOwnershipTests()
    {
        _manager = new ControllerOwnershipManager(_backend, _journal);
    }

    [Fact]
    public async Task AttachForSession_ClaimsOwnershipForInstanceAndSessionId_WithXbox360Profile()
    {
        var seat1 = InstanceName.Parse("winduo-seat1");

        var result = await _manager.AttachForSessionAsync(seat1, windowsSessionId: 2, profileName: "xbox360");

        Assert.True(result.Succeeded);
        Assert.NotNull(result.Record);
        Assert.Equal("winduo-seat1", result.Record.InstanceName);
        Assert.Equal(2, result.Record.WindowsSessionId);
        Assert.Equal("x360", result.Record.ProfileName);
        Assert.True(result.Record.Connected);
        Assert.Single(_manager.ListOwnedControllers("winduo-seat1"));
    }

    [Fact]
    public async Task AttachForSession_RefusesSessionZeroAndCrossSessionConflict()
    {
        var seat1 = InstanceName.Parse("winduo-seat1");
        var seat2 = InstanceName.Parse("winduo-seat2");

        var sessionZero = await _manager.AttachForSessionAsync(seat1, windowsSessionId: 0);
        Assert.False(sessionZero.Succeeded);
        Assert.Contains("invalid", sessionZero.ConflictReason, StringComparison.OrdinalIgnoreCase);

        var ok = await _manager.AttachForSessionAsync(seat1, windowsSessionId: 2);
        Assert.True(ok.Succeeded);

        // Seat 2 attempting to claim session 2 must be refused cleanly.
        var conflict = await _manager.AttachForSessionAsync(seat2, windowsSessionId: 2);
        Assert.False(conflict.Succeeded);
        Assert.Contains("already claimed by 'winduo-seat1'", conflict.ConflictReason, StringComparison.Ordinal);
        Assert.Empty(_manager.ListOwnedControllers("winduo-seat2"));
    }

    [Fact]
    public void TryClaimPhysicalController_PreventsTwoSessionsClaimingSameDevice()
    {
        var seat1 = InstanceName.Parse("winduo-seat1");
        var seat2 = InstanceName.Parse("winduo-seat2");

        Assert.True(_manager.TryClaimPhysicalController("USB\\VID_045E&PID_028E\\1", seat1, 2, out string? err1));
        Assert.Null(err1);

        // Idempotent for same owner & session.
        Assert.True(_manager.TryClaimPhysicalController("USB\\VID_045E&PID_028E\\1", seat1, 2, out string? errSame));
        Assert.Null(errSame);

        // Refused for a different seat.
        Assert.False(_manager.TryClaimPhysicalController("USB\\VID_045E&PID_028E\\1", seat2, 3, out string? errConflict));
        Assert.Contains("already claimed by 'winduo-seat1'", errConflict, StringComparison.Ordinal);

        // Once released by seat1, seat2 can claim it.
        Assert.False(_manager.ReleasePhysicalController("USB\\VID_045E&PID_028E\\1", seat2));
        Assert.True(_manager.ReleasePhysicalController("USB\\VID_045E&PID_028E\\1", seat1));
        Assert.True(_manager.TryClaimPhysicalController("USB\\VID_045E&PID_028E\\1", seat2, 3, out string? err2));
        Assert.Null(err2);
    }

    [Fact]
    public async Task DisconnectAndReconnect_ReattachesInExistingSessionWithoutRestart()
    {
        var seat1 = InstanceName.Parse("winduo-seat1");
        var attached = await _manager.AttachForSessionAsync(seat1, windowsSessionId: 4, profileName: "x360");
        string firstId = attached.Record!.ControllerId;

        // Disconnect detaches stale virtual handle while keeping session 4 owned by seat1.
        bool disconnected = await _manager.HandleDisconnectAsync(seat1, firstId);
        Assert.True(disconnected);
        Assert.Contains(firstId, _backend.DetachedIds);

        var afterDisconnect = Assert.Single(_manager.ListOwnedControllers("winduo-seat1"));
        Assert.False(afterDisconnect.Connected);
        Assert.NotNull(afterDisconnect.LastDisconnectedAtUtc);

        // Reconnect attaches a fresh controller in session 4 without restarting the session.
        var reconnected = await _manager.ReconnectForSessionAsync(seat1, windowsSessionId: 4);
        Assert.True(reconnected.Succeeded);
        Assert.NotNull(reconnected.Record);
        Assert.NotEqual(firstId, reconnected.Record.ControllerId);
        Assert.Equal(4, reconnected.Record.WindowsSessionId);
        Assert.Equal("x360", reconnected.Record.ProfileName);
        Assert.Equal(1, reconnected.Record.ReconnectCount);
        Assert.True(reconnected.Record.Connected);
    }

    [Fact]
    public async Task ControllerSessionHook_AttachesOnStartAndDetachesAllOnStop()
    {
        var hook = new ControllerSessionHook(_manager, _journal);
        var seat1 = InstanceName.Parse("winduo-seat1");
        var profile = new SessionProfile(
            "winduo-seat1", "winduo-seat1", DisplayProfile.PoCBaseline,
            new AudioProfile(), new GpuSelection(), new CpuAffinitySpec(),
            EnableControllerIsolation: true, VirtualControllerProfile: "x360");
        var network = new PortAllocator().Allocate(seat1);
        var ctx = new SessionHookContext(seat1, profile, WindowsSessionId: 5, network);

        await hook.OnSessionStartedAsync(ctx, CancellationToken.None);
        Assert.Single(_manager.ListOwnedControllers("winduo-seat1"));

        await hook.OnSessionStoppingAsync(ctx, CancellationToken.None);
        Assert.Empty(_manager.ListOwnedControllers("winduo-seat1"));
    }

    [Fact]
    public async Task LeakAudit_VReg162_LogsWarningsWhenSteamFilterOrHidHideWhitelistDetected()
    {
        _backend.AuditToReturn = new ControllerIsolationAudit(
            HidMaestroAvailable: false,
            SteamXboxFilterInStack: true,
            SteamWhitelistedInHidHide: true,
            DeferredNodeRestartDetected: true,
            Warnings: ["Test leak warning"]);

        var seat1 = InstanceName.Parse("winduo-seat1");
        var attached = await _manager.AttachForSessionAsync(seat1, windowsSessionId: 2, profileName: "x360");

        var risk = Xbox360ControllerAdapter.EvaluateLeakRisk(attached.Audit!);
        Assert.True(risk.HasLeakRisk);
        Assert.Contains(risk.Findings, f => f.Contains("V-REG-162", StringComparison.Ordinal));
        Assert.Contains(_journal.Snapshot("winduo-seat1"), e => e.Level == SessionEventLevel.Warning && e.Message.Contains("#162", StringComparison.Ordinal));

        var spec = Xbox360ControllerAdapter.BuildSpec(seat1, 2, new SessionProfile(
            "winduo-seat1", "winduo-seat1", DisplayProfile.PoCBaseline,
            new AudioProfile(), new GpuSelection(), new CpuAffinitySpec()));
        Assert.Equal(Xbox360ControllerAdapter.Xbox360VendorId, spec.VendorId);
        Assert.Equal(Xbox360ControllerAdapter.Xbox360ProductId, spec.ProductId);
        Assert.Equal("x360", spec.VirtualProfile);
    }

    private sealed class FakeControllerBackend : IControllerIsolationBackend
    {
        private int _seq;
        public List<string> DetachedIds { get; } = [];
        public ControllerIsolationAudit AuditToReturn { get; set; } = new(
            HidMaestroAvailable: true,
            SteamXboxFilterInStack: false,
            SteamWhitelistedInHidHide: false,
            DeferredNodeRestartDetected: false,
            Warnings: []);

        public Task<ControllerIsolationAudit> AuditIsolationAsync(int windowsSessionId, CancellationToken cancellationToken = default) =>
            Task.FromResult(AuditToReturn);

        public Task<VirtualControllerDescriptor> AttachVirtualControllerAsync(
            string instanceName,
            int windowsSessionId,
            string profileName,
            CancellationToken cancellationToken = default)
        {
            int n = Interlocked.Increment(ref _seq);
            return Task.FromResult(new VirtualControllerDescriptor(
                $"fake-pad-{n}",
                profileName,
                windowsSessionId,
                instanceName,
                DateTimeOffset.UtcNow));
        }

        public Task DetachVirtualControllerAsync(string controllerId, CancellationToken cancellationToken = default)
        {
            DetachedIds.Add(controllerId);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<VirtualControllerDescriptor>> ListActiveControllersAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<VirtualControllerDescriptor>>([]);
    }
}
