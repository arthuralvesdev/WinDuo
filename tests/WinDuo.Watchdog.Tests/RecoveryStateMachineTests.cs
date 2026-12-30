using WinDuo.Core.Watchdog;
using Xunit;

namespace WinDuo.Watchdog.Tests;

public sealed class RecoveryStateMachineTests
{
    [Fact]
    public void ExponentialBackoff_AndMaxRetries_TransitionToExhausted()
    {
        var policy = new WatchdogPolicyOptions(
            IdleGpuReleaseTimeout: TimeSpan.FromSeconds(30),
            MaxConsecutiveRecoveries: 3,
            InitialRecoveryBackoff: TimeSpan.FromSeconds(5),
            MaxRecoveryBackoff: TimeSpan.FromSeconds(30),
            HealthyResetWindow: TimeSpan.FromSeconds(60));
        var sm = new RecoveryStateMachine(policy);
        var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        // Attempt 1 allowed immediately -> 5s backoff.
        Assert.Equal(RecoveryGateDecision.Allow, sm.CanAttemptRecovery("winduo-seat1", t0));
        sm.RecordRecoveryAttempt("winduo-seat1", t0);

        Assert.Equal(RecoveryGateDecision.WaitForBackoff, sm.CanAttemptRecovery("winduo-seat1", t0.AddSeconds(4)));
        Assert.Equal(RecoveryGateDecision.Allow, sm.CanAttemptRecovery("winduo-seat1", t0.AddSeconds(5)));

        // Attempt 2 -> 10s backoff.
        sm.RecordRecoveryAttempt("winduo-seat1", t0.AddSeconds(5));
        Assert.Equal(RecoveryGateDecision.WaitForBackoff, sm.CanAttemptRecovery("winduo-seat1", t0.AddSeconds(14)));
        Assert.Equal(RecoveryGateDecision.Allow, sm.CanAttemptRecovery("winduo-seat1", t0.AddSeconds(15)));

        // Attempt 3 -> hits MaxConsecutiveRecoveries (3), so next check is ExhaustedMarkFaulted.
        sm.RecordRecoveryAttempt("winduo-seat1", t0.AddSeconds(15));
        Assert.Equal(RecoveryGateDecision.ExhaustedMarkFaulted, sm.CanAttemptRecovery("winduo-seat1", t0.AddMinutes(5)));
    }

    [Fact]
    public void HealthyWindow_ResetsConsecutiveRecoveryCounter()
    {
        var policy = new WatchdogPolicyOptions(
            IdleGpuReleaseTimeout: TimeSpan.FromSeconds(30),
            MaxConsecutiveRecoveries: 2,
            InitialRecoveryBackoff: TimeSpan.FromSeconds(5),
            HealthyResetWindow: TimeSpan.FromSeconds(60));
        var sm = new RecoveryStateMachine(policy);
        var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        sm.RecordRecoveryAttempt("winduo-seat1", t0);
        Assert.Equal(1, sm.GetSnapshot("winduo-seat1")!.ConsecutiveRecoveries);

        // Healthy for 30s -> not yet reset.
        sm.RecordHealthySample("winduo-seat1", t0.AddSeconds(10));
        sm.RecordHealthySample("winduo-seat1", t0.AddSeconds(40));
        Assert.Equal(1, sm.GetSnapshot("winduo-seat1")!.ConsecutiveRecoveries);

        // Healthy for 60s -> counter resets to 0.
        sm.RecordHealthySample("winduo-seat1", t0.AddSeconds(70));
        Assert.Equal(0, sm.GetSnapshot("winduo-seat1")!.ConsecutiveRecoveries);
    }
}
