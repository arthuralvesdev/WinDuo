using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;
using WinDuo.Core.Services;
using Xunit;

namespace WinDuo.Core.Tests;

/// <summary>
/// Unit tests for #5 / V-REG-101A / V-REG-101B desktop lock and UAC Secure Desktop interpretation.
/// </summary>
public sealed class SecureDesktopStateInterpreterTests
{
    [Fact]
    public void Interpret_ConsentUiActive_ReturnsSecureDesktopUac()
    {
        var obs = SecureDesktopStateInterpreter.Interpret(new RawDesktopProbeSignals(
            WindowsSessionId: 3,
            SessionConnected: true,
            SessionLockedFlag: false,
            ConsentUiActive: true,
            InputDesktopName: "Winlogon"));

        Assert.Equal(SecureDesktopProbeStatus.Available, obs.Status);
        Assert.Equal(SecureDesktopKind.SecureDesktopUac, obs.Kind);
        Assert.Equal(
            DesktopAccessState.SecureDesktopUac,
            SecureDesktopStateInterpreter.CombineWithWtsAccess(DesktopAccessState.Accessible, obs));
    }

    [Fact]
    public void Interpret_WtsSessionLockedFlag_ReturnsLocked()
    {
        var obs = SecureDesktopStateInterpreter.Interpret(new RawDesktopProbeSignals(
            WindowsSessionId: 3,
            SessionConnected: true,
            SessionLockedFlag: true,
            ConsentUiActive: false,
            InputDesktopName: null));

        Assert.Equal(SecureDesktopProbeStatus.Available, obs.Status);
        Assert.Equal(SecureDesktopKind.Locked, obs.Kind);
        Assert.Equal(
            DesktopAccessState.Locked,
            SecureDesktopStateInterpreter.CombineWithWtsAccess(DesktopAccessState.Accessible, obs));
    }

    [Fact]
    public void Interpret_WinlogonInputDesktopWithoutLockFlag_ReturnsSecureDesktopUac()
    {
        var obs = SecureDesktopStateInterpreter.Interpret(new RawDesktopProbeSignals(
            WindowsSessionId: 3,
            SessionConnected: true,
            SessionLockedFlag: false,
            ConsentUiActive: false,
            InputDesktopName: "Winlogon"));

        Assert.Equal(SecureDesktopKind.SecureDesktopUac, obs.Kind);
    }

    [Fact]
    public void Interpret_OpenInputDesktopAccessDenied_ReturnsAccessDenied()
    {
        var obs = SecureDesktopStateInterpreter.Interpret(new RawDesktopProbeSignals(
            WindowsSessionId: 3,
            SessionConnected: true,
            SessionLockedFlag: null,
            ConsentUiActive: false,
            InputDesktopName: null,
            InputDesktopAccessDenied: true));

        Assert.Equal(SecureDesktopKind.AccessDenied, obs.Kind);
        Assert.Equal(
            DesktopAccessState.AccessDenied,
            SecureDesktopStateInterpreter.CombineWithWtsAccess(DesktopAccessState.Accessible, obs));
    }

    [Fact]
    public void Interpret_DefaultDesktopUnlocked_ReturnsAccessible()
    {
        var obs = SecureDesktopStateInterpreter.Interpret(new RawDesktopProbeSignals(
            WindowsSessionId: 3,
            SessionConnected: true,
            SessionLockedFlag: false,
            ConsentUiActive: false,
            InputDesktopName: "Default"));

        Assert.Equal(SecureDesktopKind.DefaultDesktop, obs.Kind);
        Assert.Equal(
            DesktopAccessState.Accessible,
            SecureDesktopStateInterpreter.CombineWithWtsAccess(DesktopAccessState.Accessible, obs));
    }

    [Fact]
    public void CombineWithWtsAccess_WhenProbeUnavailableOrNotImplemented_PreservesWtsAccessHonestly()
    {
        var unavailable = new SecureDesktopObservation(3, SecureDesktopProbeStatus.Unavailable, SecureDesktopKind.Unknown);
        var notImplemented = new SecureDesktopObservation(3, SecureDesktopProbeStatus.NotImplemented, SecureDesktopKind.Unknown);

        Assert.Equal(DesktopAccessState.Accessible, SecureDesktopStateInterpreter.CombineWithWtsAccess(DesktopAccessState.Accessible, unavailable));
        Assert.Equal(DesktopAccessState.Accessible, SecureDesktopStateInterpreter.CombineWithWtsAccess(DesktopAccessState.Accessible, notImplemented));
        Assert.Equal(DesktopAccessState.Disconnected, SecureDesktopStateInterpreter.CombineWithWtsAccess(DesktopAccessState.Disconnected, unavailable));
    }
}
