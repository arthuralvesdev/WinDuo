using WinDuo.Core.Domain;
using WinDuo.Core.Services;
using Xunit;

namespace WinDuo.Core.Tests;

/// <summary>Regression guards for OpenStreamMultiSeat #154 (DPI) and #101 (UAC / lock screen).</summary>
public sealed class PolicyRegressionTests
{
    private static SessionProfile Profile(bool normalize = true, int dpi = 100) =>
        new("winduo-seat1", "winduo-seat1", DisplayProfile.PoCBaseline with { DpiScalePercent = dpi },
            new AudioProfile(), new GpuSelection(), new CpuAffinitySpec(), NormalizeDpiOnStart: normalize);

    [Theory]
    [InlineData(150)]
    [InlineData(200)]
    public void Dpi154_HighScaling_IsNormalizedTo100(int observed)
    {
        var result = DpiNormalizationPolicy.Evaluate(Profile(), observed);
        Assert.True(result.RequiresNormalization);
        Assert.True(result.HighRiskForBlackScreen);
        Assert.Equal(100, result.TargetDpiScalePercent);
    }

    [Fact]
    public void Dpi154_Baseline_NoAction()
    {
        var result = DpiNormalizationPolicy.Evaluate(Profile(), 100);
        Assert.False(result.RequiresNormalization);
        Assert.False(result.HighRiskForBlackScreen);
    }

    [Fact]
    public void Dpi154_UserOptOutAt200_KeepsScalingButFlagsRisk()
    {
        var result = DpiNormalizationPolicy.Evaluate(Profile(normalize: false, dpi: 200), 200);
        Assert.False(result.RequiresNormalization);
        Assert.True(result.HighRiskForBlackScreen);
    }

    [Theory]
    [InlineData(90, 100)]
    [InlineData(130, 125)]
    [InlineData(260, 200)]
    public void Dpi_NormalizeSupportedLevel_SnapsToKnownLevels(int requested, int expected)
    {
        Assert.Equal(expected, DpiNormalizationPolicy.NormalizeSupportedLevel(requested));
    }

    [Theory]
    [InlineData(DesktopAccessState.Locked, DesktopAccessAction.WaitForUnlockAndRetryCapture)]
    [InlineData(DesktopAccessState.AccessDenied, DesktopAccessAction.WaitForUnlockAndRetryCapture)]
    [InlineData(DesktopAccessState.SecureDesktopUac, DesktopAccessAction.PauseCaptureDuringSecureDesktop)]
    [InlineData(DesktopAccessState.Disconnected, DesktopAccessAction.ReconnectRdpSession)]
    [InlineData(DesktopAccessState.Accessible, DesktopAccessAction.Proceed)]
    public void Uac101_DesktopTransitions_NeverFreezeSession(DesktopAccessState state, DesktopAccessAction expected)
    {
        var decision = UacAndLockPolicyGuard.Evaluate(state, SessionIntegrityLevel.SystemService);
        Assert.Equal(expected, decision.Action);
        Assert.False(decision.ShouldFreezeSession);
    }

    [Fact]
    public void Uac101_ElevatedWindowWithMediumAgent_FlagsUipiBoundary()
    {
        var decision = UacAndLockPolicyGuard.Evaluate(
            DesktopAccessState.Accessible, SessionIntegrityLevel.MediumUser, elevatedWindowDetected: true);
        Assert.Equal(DesktopAccessAction.FlagIntegrityBoundaryWarning, decision.Action);
    }
}
