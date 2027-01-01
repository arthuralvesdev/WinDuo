using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;
using WinDuo.Core.Services;

namespace WinDuo.Core.Watchdog;

public enum SessionHealthStatus
{
    Healthy = 0,
    Degraded = 1,
    IdleGpuAllocated = 2,
    HeldForDesktopLock = 3,
    HeldForSecureDesktop = 4,
    UnknownTelemetry = 5,
    AbandonedOrCrashed = 6
}

public enum WatchdogRecommendedAction
{
    None = 0,
    ReleaseIdleGpu = 1,
    RestartStreamingHost = 2,
    FullSessionRecovery = 3,
    HoldForDesktopUnlock = 4,
    PauseForSecureDesktop = 5,
    NormalizeDpi = 6,
    RearmStreamingHost = 7,
    ResumeAfterDesktopHold = 8
}

public sealed record WatchdogPolicyOptions(
    TimeSpan IdleGpuReleaseTimeout,
    double IdleGpuUtilizationThresholdPercent = 5.0,
    long IdleVramThresholdMb = 128,
    int MaxConsecutiveRecoveries = 3,
    TimeSpan? InitialRecoveryBackoff = null,
    TimeSpan? MaxRecoveryBackoff = null,
    TimeSpan? HealthyResetWindow = null,
    TimeSpan? IdleGpuRearmDelay = null,
    int MaxIdleGpuRecyclesWithoutClient = 2)
{
    public static WatchdogPolicyOptions Default { get; } = new(
        IdleGpuReleaseTimeout: TimeSpan.FromSeconds(30),
        IdleGpuUtilizationThresholdPercent: 5.0,
        IdleVramThresholdMb: 128,
        MaxConsecutiveRecoveries: 3,
        InitialRecoveryBackoff: TimeSpan.FromSeconds(5),
        MaxRecoveryBackoff: TimeSpan.FromSeconds(60),
        HealthyResetWindow: TimeSpan.FromSeconds(60),
        IdleGpuRearmDelay: TimeSpan.FromSeconds(2),
        MaxIdleGpuRecyclesWithoutClient: 2);

    public TimeSpan EffectiveInitialBackoff => InitialRecoveryBackoff ?? TimeSpan.FromSeconds(5);
    public TimeSpan EffectiveMaxBackoff => MaxRecoveryBackoff ?? TimeSpan.FromSeconds(60);
    public TimeSpan EffectiveHealthyResetWindow => HealthyResetWindow ?? TimeSpan.FromSeconds(60);
    public TimeSpan EffectiveIdleGpuRearmDelay => IdleGpuRearmDelay ?? TimeSpan.FromSeconds(2);
}

public sealed record SessionHealthObservation(
    SessionRuntimeInfo Session,
    SessionProfile Profile,
    bool? RdpProcessAlive,
    bool? StreamingHostAlive,
    DesktopAccessState DesktopAccess,
    int? ObservedDpiScalePercent,
    GpuSessionTelemetry Telemetry,
    bool StreamingIntentionallySuspended,
    DateTimeOffset ObservedAtUtc,
    bool ReadyToRearmStreamingHost = false,
    bool StreamingPausedForDesktopHold = false);

public sealed record SessionHealthReport(
    string InstanceName,
    SessionHealthStatus Status,
    WatchdogRecommendedAction RecommendedAction,
    bool HasIdleGpuLeak,
    bool HasDpiDrift,
    int? TargetDpiScalePercent,
    IReadOnlyList<string> Findings);

/// <summary>
/// Pure, OS-independent health evaluator for a single WinDuo-managed session.
/// Evaluates process liveness, desktop access (#101), DPI drift (#154), capture stalls, and
/// post-disconnect idle GPU allocation without ever inventing missing telemetry values.
/// </summary>
public static class SessionHealthEvaluator
{
    public static SessionHealthReport Evaluate(SessionHealthObservation obs, WatchdogPolicyOptions policy)
    {
        ArgumentNullException.ThrowIfNull(obs);
        ArgumentNullException.ThrowIfNull(policy);

        var findings = new List<string>();
        bool hasDpiDrift = false;
        int? targetDpi = null;

        if (obs.ObservedDpiScalePercent is int dpi)
        {
            var dpiEval = DpiNormalizationPolicy.Evaluate(obs.Profile, dpi);
            if (dpiEval.RequiresNormalization)
            {
                hasDpiDrift = true;
                targetDpi = dpiEval.TargetDpiScalePercent;
                findings.Add(dpiEval.Reason);
            }
            else if (dpiEval.HighRiskForBlackScreen)
            {
                findings.Add(dpiEval.Reason);
            }
        }

        // 1. RDP client or Windows session lost -> full session recovery.
        if (obs.RdpProcessAlive == false || obs.DesktopAccess == DesktopAccessState.Disconnected)
        {
            findings.Add(obs.RdpProcessAlive == false
                ? "Tracked RDP client process exited unexpectedly."
                : "Windows RDP session reported Disconnected.");

            return new SessionHealthReport(
                obs.Session.InstanceName,
                SessionHealthStatus.AbandonedOrCrashed,
                WatchdogRecommendedAction.FullSessionRecovery,
                HasIdleGpuLeak: false,
                HasDpiDrift: hasDpiDrift,
                TargetDpiScalePercent: targetDpi,
                Findings: findings);
        }

        // 2. Desktop lock / UAC (#101): hold cleanly, never enter a restart/black-screen loop.
        var desktopDecision = UacAndLockPolicyGuard.Evaluate(obs.DesktopAccess, obs.Session.AgentIntegrity);
        if (desktopDecision.Action == DesktopAccessAction.PauseCaptureDuringSecureDesktop)
        {
            findings.Add(desktopDecision.Guidance);
            return new SessionHealthReport(
                obs.Session.InstanceName,
                SessionHealthStatus.HeldForSecureDesktop,
                WatchdogRecommendedAction.PauseForSecureDesktop,
                HasIdleGpuLeak: false,
                HasDpiDrift: hasDpiDrift,
                TargetDpiScalePercent: targetDpi,
                Findings: findings);
        }

        if (desktopDecision.Action == DesktopAccessAction.WaitForUnlockAndRetryCapture)
        {
            findings.Add(desktopDecision.Guidance);
            return new SessionHealthReport(
                obs.Session.InstanceName,
                SessionHealthStatus.HeldForDesktopLock,
                WatchdogRecommendedAction.HoldForDesktopUnlock,
                HasIdleGpuLeak: false,
                HasDpiDrift: hasDpiDrift,
                TargetDpiScalePercent: targetDpi,
                Findings: findings);
        }

        // 3. Streaming host paused during lock screen or UAC Secure Desktop (#5, #101):
        // desktop is accessible again -> automatically resume capture without manual intervention.
        if (obs.StreamingPausedForDesktopHold)
        {
            findings.Add("Desktop is accessible again after lock/Secure Desktop hold; resuming streaming capture (#101).");
            return new SessionHealthReport(
                obs.Session.InstanceName,
                SessionHealthStatus.Degraded,
                WatchdogRecommendedAction.ResumeAfterDesktopHold,
                HasIdleGpuLeak: false,
                HasDpiDrift: hasDpiDrift,
                TargetDpiScalePercent: targetDpi,
                Findings: findings);
        }

        // 4. Streaming host intentionally suspended after idle GPU release: rearm once cooldown elapses
        // so new Moonlight clients can connect again without a manual 'winduo recover'.
        if (obs.StreamingIntentionallySuspended)
        {
            if (obs.ReadyToRearmStreamingHost)
            {
                findings.Add("Idle GPU release cooldown elapsed; rearming fresh streaming host to accept new client connections.");
                return new SessionHealthReport(
                    obs.Session.InstanceName,
                    SessionHealthStatus.Degraded,
                    WatchdogRecommendedAction.RearmStreamingHost,
                    HasIdleGpuLeak: false,
                    HasDpiDrift: hasDpiDrift,
                    TargetDpiScalePercent: targetDpi,
                    Findings: findings);
            }
        }
        else if (obs.StreamingHostAlive == false)
        {
            findings.Add("Tracked streaming host process exited unexpectedly while Windows session is still active.");
            return new SessionHealthReport(
                obs.Session.InstanceName,
                SessionHealthStatus.AbandonedOrCrashed,
                WatchdogRecommendedAction.RestartStreamingHost,
                HasIdleGpuLeak: false,
                HasDpiDrift: hasDpiDrift,
                TargetDpiScalePercent: targetDpi,
                Findings: findings);
        }

        // 4. Active client capture stall / black-frame freeze -> restart streaming host.
        if (obs.Telemetry.CaptureStalledOrBlackFrame == true)
        {
            findings.Add("Streaming capture reported stalled or black frames.");
            return new SessionHealthReport(
                obs.Session.InstanceName,
                SessionHealthStatus.Degraded,
                WatchdogRecommendedAction.RestartStreamingHost,
                HasIdleGpuLeak: false,
                HasDpiDrift: hasDpiDrift,
                TargetDpiScalePercent: targetDpi,
                Findings: findings);
        }

        // 5. Post-disconnect idle GPU / encoder allocation check.
        // Only evaluated when ClientConnected is KNOWN to be false (never guessed from null).
        if (!obs.StreamingIntentionallySuspended &&
            obs.Telemetry.ClientConnected == false &&
            obs.Session.LastClientDisconnectUtc is DateTimeOffset disconnectedAt)
        {
            bool gpuStillAllocated =
                obs.Telemetry.EncoderSessionActive == true ||
                (obs.Telemetry.AllocatedVramMb is long vram && vram >= policy.IdleVramThresholdMb) ||
                (obs.Telemetry.GpuUtilizationPercent is double util && util >= policy.IdleGpuUtilizationThresholdPercent);

            if (gpuStillAllocated)
            {
                TimeSpan elapsed = obs.ObservedAtUtc - disconnectedAt;
                if (elapsed >= policy.IdleGpuReleaseTimeout)
                {
                    findings.Add(
                        $"GPU/encoder resources remain allocated {elapsed.TotalSeconds:0.#}s after client disconnect " +
                        $"(timeout {policy.IdleGpuReleaseTimeout.TotalSeconds:0.#}s; encoder={obs.Telemetry.EncoderSessionActive}, " +
                        $"vramMb={obs.Telemetry.AllocatedVramMb}, gpuPct={obs.Telemetry.GpuUtilizationPercent}).");

                    return new SessionHealthReport(
                        obs.Session.InstanceName,
                        SessionHealthStatus.IdleGpuAllocated,
                        WatchdogRecommendedAction.ReleaseIdleGpu,
                        HasIdleGpuLeak: true,
                        HasDpiDrift: hasDpiDrift,
                        TargetDpiScalePercent: targetDpi,
                        Findings: findings);
                }

                findings.Add(
                    $"Client disconnected {elapsed.TotalSeconds:0.#}s ago with GPU still allocated; waiting until {policy.IdleGpuReleaseTimeout.TotalSeconds:0.#}s before releasing.");
            }
        }

        // 6. DPI drift (#154).
        if (hasDpiDrift)
        {
            return new SessionHealthReport(
                obs.Session.InstanceName,
                SessionHealthStatus.Degraded,
                WatchdogRecommendedAction.NormalizeDpi,
                HasIdleGpuLeak: false,
                HasDpiDrift: true,
                TargetDpiScalePercent: targetDpi,
                Findings: findings);
        }

        // 7. Honest reporting when GPU telemetry probe is not implemented or unavailable.
        if (obs.Telemetry.ProbeStatus is TelemetryProbeStatus.NotImplemented or TelemetryProbeStatus.Unavailable)
        {
            findings.Add(obs.Telemetry.DiagnosticNote ?? $"GPU telemetry probe status is {obs.Telemetry.ProbeStatus}; GPU/encoder idle state is unknown.");
            return new SessionHealthReport(
                obs.Session.InstanceName,
                SessionHealthStatus.UnknownTelemetry,
                WatchdogRecommendedAction.None,
                HasIdleGpuLeak: false,
                HasDpiDrift: false,
                TargetDpiScalePercent: null,
                Findings: findings);
        }

        return new SessionHealthReport(
            obs.Session.InstanceName,
            SessionHealthStatus.Healthy,
            WatchdogRecommendedAction.None,
            HasIdleGpuLeak: false,
            HasDpiDrift: false,
            TargetDpiScalePercent: null,
            Findings: findings);
    }
}
