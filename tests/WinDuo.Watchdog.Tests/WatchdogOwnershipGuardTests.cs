using WinDuo.Core.Domain;
using WinDuo.Core.Watchdog;
using Xunit;

namespace WinDuo.Watchdog.Tests;

public sealed class WatchdogOwnershipGuardTests
{
    private static SessionRuntimeInfo CreateSession(
        string name = "winduo-seat1",
        int? sessionId = 4,
        int? rdpPid = 1001,
        int? streamingPid = 1002) =>
        new(
            InstanceName: name,
            State: SessionState.Running,
            WindowsSessionId: sessionId,
            Network: null,
            RdpClientProcessId: rdpPid,
            StreamingHostProcessId: streamingPid,
            DesktopAccess: DesktopAccessState.Accessible,
            AgentIntegrity: SessionIntegrityLevel.SystemService,
            ActiveDpiScalePercent: 100,
            ClientConnected: true,
            StartedAtUtc: DateTimeOffset.UnixEpoch,
            LastClientDisconnectUtc: null,
            LastError: null);

    [Fact]
    public void CanTerminateProcess_AllowsOnlyTrackedWinDuoPids()
    {
        var session = CreateSession();

        Assert.True(WatchdogOwnershipGuard.CanTerminateProcess(session, 1001));
        Assert.True(WatchdogOwnershipGuard.CanTerminateProcess(session, 1002));

        // Foreign PIDs, zero, and negative PIDs are strictly refused.
        Assert.False(WatchdogOwnershipGuard.CanTerminateProcess(session, 9999));
        Assert.False(WatchdogOwnershipGuard.CanTerminateProcess(session, 0));
        Assert.False(WatchdogOwnershipGuard.CanTerminateProcess(session, -1));
    }

    [Fact]
    public void CanTerminateProcess_RefusesNonWinDuoInstanceNames()
    {
        var foreignSession = CreateSession(name: "console-user");

        Assert.False(WatchdogOwnershipGuard.IsManagedInstanceName("console-user"));
        Assert.False(WatchdogOwnershipGuard.CanTerminateProcess(foreignSession, 1001));
        Assert.False(WatchdogOwnershipGuard.CanTerminateProcess(foreignSession, 1002));
    }

    [Fact]
    public void CanLogoffSession_RefusesSessionZeroAndForeignSessions()
    {
        var session = CreateSession(sessionId: 4);

        Assert.True(WatchdogOwnershipGuard.CanLogoffSession(session, 4));
        Assert.False(WatchdogOwnershipGuard.CanLogoffSession(session, 0));
        Assert.False(WatchdogOwnershipGuard.CanLogoffSession(session, 1));
        Assert.False(WatchdogOwnershipGuard.CanLogoffSession(session, 5));

        var sessionZero = CreateSession(sessionId: 0);
        Assert.False(WatchdogOwnershipGuard.CanLogoffSession(sessionZero, 0));

        var foreign = CreateSession(name: "Administrator", sessionId: 2);
        Assert.False(WatchdogOwnershipGuard.CanLogoffSession(foreign, 2));
    }
}
