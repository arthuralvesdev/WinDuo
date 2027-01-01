using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;
using WinDuo.Core.Services;

namespace WinDuo.Core.Watchdog;

public sealed record WatchdogSessionOutcome(
    string InstanceName,
    SessionHealthStatus HealthStatus,
    WatchdogRecommendedAction RecommendedAction,
    string ActionTaken,
    IReadOnlyList<string> Findings);

public sealed record WatchdogCycleSummary(
    DateTimeOffset CompletedAtUtc,
    IReadOnlyList<WatchdogSessionOutcome> Sessions);

/// <summary>
/// Orchestrates periodic health checks, idle GPU release-and-rearm, DPI normalization checks, and
/// bounded recovery for WinDuo-managed sessions.
/// Strictly enforces <see cref="WatchdogOwnershipGuard"/> and serializes every state mutation with
/// <c>start</c>/<c>stop</c>/<c>recover</c> via <see cref="SessionOrchestrator.ExecuteExclusiveAsync{T}"/>,
/// re-evaluating live session state before acting so a manual <c>stop</c> always wins.
/// </summary>
public sealed class GpuWatchdogEngine(
    SessionOrchestrator orchestrator,
    ISessionPlatform platform,
    IProcessRunner processRunner,
    IGpuMonitor gpuMonitor,
    SessionEventJournal journal,
    WatchdogPolicyOptions? policy = null,
    TimeProvider? timeProvider = null,
    ISecureDesktopProbe? secureDesktopProbe = null)
{
    private readonly WatchdogPolicyOptions _policy = policy ?? WatchdogPolicyOptions.Default;
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly RecoveryStateMachine _recovery = new(policy ?? WatchdogPolicyOptions.Default);

    public RecoveryStateMachine RecoveryState => _recovery;

    public async Task<WatchdogCycleSummary> RunCycleAsync(CancellationToken cancellationToken = default)
    {
        var outcomes = new List<WatchdogSessionOutcome>();
        var sessions = orchestrator.ListSessions();

        foreach (var session in sessions)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Skip stopped, starting, stopping, or already-faulted sessions.
            if (session.State is SessionState.Stopped or SessionState.Starting or SessionState.Stopping or SessionState.Faulted)
            {
                if (session.State == SessionState.Stopped)
                {
                    _recovery.Reset(session.InstanceName);
                }

                continue;
            }

            if (!WatchdogOwnershipGuard.IsManagedInstanceName(session.InstanceName))
            {
                journal.Record(session.InstanceName, SessionEventLevel.Warning, "Watchdog skipped non-managed instance name.");
                continue;
            }

            var instance = InstanceName.Parse(session.InstanceName);
            var profile = orchestrator.GetProfile(instance);
            if (profile is null)
            {
                continue;
            }

            var outcome = await InspectAndActAsync(instance, session, cancellationToken);
            if (outcome is not null)
            {
                outcomes.Add(outcome);
            }
        }

        return new WatchdogCycleSummary(_time.GetUtcNow(), outcomes);
    }

    private async Task<WatchdogSessionOutcome?> InspectAndActAsync(
        InstanceName instance,
        SessionRuntimeInfo observedSession,
        CancellationToken cancellationToken)
    {
        DateTimeOffset probeTime = _time.GetUtcNow();

        // 1. Read-only probes (performed outside the per-instance lock so slow OS probes never block 'stop').
        bool? rdpAlive = observedSession.RdpClientProcessId is int rdpPid &&
                         WatchdogOwnershipGuard.CanTerminateProcess(observedSession, rdpPid)
            ? await processRunner.IsRunningAsync(rdpPid, cancellationToken)
            : null;

        bool? streamingAlive = observedSession.StreamingHostProcessId is int streamPid &&
                               WatchdogOwnershipGuard.CanTerminateProcess(observedSession, streamPid)
            ? await processRunner.IsRunningAsync(streamPid, cancellationToken)
            : null;

        DesktopAccessState desktopAccess = observedSession.DesktopAccess;
        int? observedDpi = observedSession.ActiveDpiScalePercent;
        if (observedSession.WindowsSessionId is int sid && WatchdogOwnershipGuard.CanLogoffSession(observedSession, sid))
        {
            desktopAccess = await platform.QueryDesktopAccessAsync(sid, cancellationToken);
            if (secureDesktopProbe is not null && desktopAccess != DesktopAccessState.Disconnected)
            {
                var secureObs = await secureDesktopProbe.ProbeSessionAsync(sid, cancellationToken);
                desktopAccess = SecureDesktopStateInterpreter.CombineWithWtsAccess(desktopAccess, secureObs);
            }

            observedDpi = await platform.QueryDpiScaleAsync(sid, cancellationToken);
        }

        GpuSessionTelemetry telemetry = await SampleGpuSafeAsync(observedSession, probeTime, cancellationToken);

        // 2. Acquire the per-instance lifecycle lock, re-evaluate live state, and act atomically.
        return await orchestrator.ExecuteExclusiveAsync<WatchdogSessionOutcome?>(instance, async (scope, ct) =>
        {
            var live = scope.CurrentSession;
            var liveProfile = scope.Profile;

            // Re-evaluate state under the lock: if a manual stop/start/recover happened during probing,
            // abort immediately without overwriting the manual action.
            if (live is null ||
                liveProfile is null ||
                live.State is SessionState.Stopped or SessionState.Stopping or SessionState.Starting or SessionState.Faulted)
            {
                if (live?.State == SessionState.Stopped)
                {
                    _recovery.Reset(instance.Value);
                }

                return new WatchdogSessionOutcome(
                    instance.Value,
                    SessionHealthStatus.Healthy,
                    WatchdogRecommendedAction.None,
                    "aborted-state-changed",
                    [$"Session state changed to {live?.State.ToString() ?? "missing"} during watchdog cycle; skipping action."]);
            }

            if (live.StartedAtUtc != observedSession.StartedAtUtc)
            {
                return new WatchdogSessionOutcome(
                    instance.Value,
                    SessionHealthStatus.Healthy,
                    WatchdogRecommendedAction.None,
                    "aborted-session-replaced",
                    ["Session was restarted or replaced during watchdog cycle; skipping stale probe."]);
            }

            DateTimeOffset now = _time.GetUtcNow();

            if (live.WindowsSessionId is int liveSid && liveSid == observedSession.WindowsSessionId)
            {
                scope.UpdateObservedDesktop(desktopAccess, observedDpi);
            }

            if (telemetry.ClientConnected is bool connected)
            {
                scope.ReportClientConnection(connected);
                if (connected)
                {
                    _recovery.RecordClientConnected(instance.Value);
                }

                live = scope.CurrentSession ?? live;
            }

            bool suspendedForIdleGpu = _recovery.IsStreamingSuspendedForIdleGpu(instance.Value);
            bool readyToRearm = _recovery.IsReadyToRearmStreamingHost(instance.Value, now);
            bool pausedForDesktopHold = _recovery.IsStreamingPausedForDesktopHold(instance.Value);

            var observation = new SessionHealthObservation(
                Session: live,
                Profile: liveProfile,
                RdpProcessAlive: rdpAlive,
                StreamingHostAlive: streamingAlive,
                DesktopAccess: desktopAccess,
                ObservedDpiScalePercent: observedDpi,
                Telemetry: telemetry,
                StreamingIntentionallySuspended: suspendedForIdleGpu,
                ObservedAtUtc: now,
                ReadyToRearmStreamingHost: readyToRearm,
                StreamingPausedForDesktopHold: pausedForDesktopHold);

            var report = SessionHealthEvaluator.Evaluate(observation, _policy);
            string actionTaken = await ExecuteActionAsync(instance, scope, live, report, now, ct);

            return new WatchdogSessionOutcome(
                instance.Value,
                report.Status,
                report.RecommendedAction,
                actionTaken,
                report.Findings);
        }, cancellationToken);
    }

    private async Task<GpuSessionTelemetry> SampleGpuSafeAsync(
        SessionRuntimeInfo session,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        try
        {
            return await gpuMonitor.SampleSessionAsync(session, cancellationToken);
        }
        catch (PlatformNotSupportedException ex)
        {
            return new GpuSessionTelemetry(
                InstanceName: session.InstanceName,
                WindowsSessionId: session.WindowsSessionId,
                ProbeStatus: TelemetryProbeStatus.NotImplemented,
                AdapterLuid: null,
                GpuUtilizationPercent: null,
                AllocatedVramMb: null,
                EncoderSessionActive: null,
                ClientConnected: null,
                CaptureStalledOrBlackFrame: null,
                SampledAtUtc: now,
                DiagnosticNote: ex.Message);
        }
    }

    private async Task<string> ExecuteActionAsync(
        InstanceName instance,
        SessionExclusiveScope scope,
        SessionRuntimeInfo session,
        SessionHealthReport report,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        switch (report.RecommendedAction)
        {
            case WatchdogRecommendedAction.None:
                if (report.Status == SessionHealthStatus.UnknownTelemetry)
                {
                    if (_recovery.TryMarkUnknownTelemetryWarningLogged(instance.Value))
                    {
                        journal.Record(instance.Value, SessionEventLevel.Info, FirstFinding(report.Findings, "GPU telemetry is unknown/unimplemented."));
                    }
                }
                else if (report.Status == SessionHealthStatus.Healthy)
                {
                    _recovery.RecordHealthySample(instance.Value, now);
                    if (session.State == SessionState.Degraded && !_recovery.IsStreamingSuspendedForIdleGpu(instance.Value))
                    {
                        scope.SetState(SessionState.Running);
                    }
                }

                return "none";

            case WatchdogRecommendedAction.HoldForDesktopUnlock:
                return await HandleDesktopHoldAsync(
                    instance,
                    scope,
                    session,
                    report,
                    isSecureDesktop: false,
                    cancellationToken);

            case WatchdogRecommendedAction.PauseForSecureDesktop:
                return await HandleDesktopHoldAsync(
                    instance,
                    scope,
                    session,
                    report,
                    isSecureDesktop: true,
                    cancellationToken);

            case WatchdogRecommendedAction.ResumeAfterDesktopHold:
                return await HandleResumeAfterDesktopHoldAsync(instance, scope, report, cancellationToken);

            case WatchdogRecommendedAction.NormalizeDpi:
                return await HandleDpiDriftAsync(instance, scope, session, report, cancellationToken);

            case WatchdogRecommendedAction.ReleaseIdleGpu:
                return await HandleIdleGpuReleaseAsync(instance, scope, session, report, now, cancellationToken);

            case WatchdogRecommendedAction.RearmStreamingHost:
                return await HandleRearmStreamingHostAsync(instance, scope, report, cancellationToken);

            case WatchdogRecommendedAction.RestartStreamingHost:
                return await HandleBoundedRecoveryAsync(
                    instance,
                    scope,
                    report,
                    now,
                    isFullRecovery: false,
                    cancellationToken);

            case WatchdogRecommendedAction.FullSessionRecovery:
                return await HandleBoundedRecoveryAsync(
                    instance,
                    scope,
                    report,
                    now,
                    isFullRecovery: true,
                    cancellationToken);

            default:
                return "none";
        }
    }

    private async Task<string> HandleDesktopHoldAsync(
        InstanceName instance,
        SessionExclusiveScope scope,
        SessionRuntimeInfo session,
        SessionHealthReport report,
        bool isSecureDesktop,
        CancellationToken cancellationToken)
    {
        string reason = FirstFinding(
            report.Findings,
            isSecureDesktop
                ? "Secure Desktop (UAC) active; capture paused without bypassing UAC (#101)."
                : "Desktop locked; holding capture without entering a restart loop (#101).");

        // Pause streaming capture cleanly if it is currently running, keeping the Windows session alive.
        if (session.StreamingHostProcessId is int pid && WatchdogOwnershipGuard.CanTerminateProcess(session, pid))
        {
            await scope.SuspendStreamingAsync(reason, cancellationToken);
            _recovery.RecordDesktopHoldPause(instance.Value);
        }

        scope.SetState(SessionState.Degraded, reason);
        journal.Record(
            instance.Value,
            isSecureDesktop ? SessionEventLevel.Info : SessionEventLevel.Warning,
            reason);

        return isSecureDesktop ? "paused-secure-desktop" : "held-desktop-lock";
    }

    private async Task<string> HandleResumeAfterDesktopHoldAsync(
        InstanceName instance,
        SessionExclusiveScope scope,
        SessionHealthReport report,
        CancellationToken cancellationToken)
    {
        string reason = FirstFinding(report.Findings, "Desktop unlocked; resuming streaming capture (#101).");
        try
        {
            await scope.RestartStreamingHostAsync(reason, cancellationToken);
            _recovery.RecordDesktopHoldResumed(instance.Value);
            return "resumed-after-desktop-hold";
        }
#pragma warning disable CA1031 // Resume failure must not crash the watchdog loop.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            scope.SetState(SessionState.Degraded, $"Failed to resume capture after desktop unlock: {ex.Message}");
            journal.Record(instance.Value, SessionEventLevel.Error, $"Failed to resume capture after desktop unlock: {ex.Message}");
            return "resume-after-hold-failed";
        }
    }

    private async Task<string> HandleIdleGpuReleaseAsync(
        InstanceName instance,
        SessionExclusiveScope scope,
        SessionRuntimeInfo session,
        SessionHealthReport report,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        string reason = FirstFinding(report.Findings, "Idle GPU/encoder allocated after client disconnect.");

        if (_recovery.HasExceededIdleGpuRecycleLimit(instance.Value))
        {
            if (session.StreamingHostProcessId is int limitPid && WatchdogOwnershipGuard.CanTerminateProcess(session, limitPid))
            {
                await scope.SuspendStreamingAsync(reason, cancellationToken);
            }

            string faultMsg = $"GPU remained allocated across {_policy.MaxIdleGpuRecyclesWithoutClient} consecutive idle recycles without a client connection; holding streaming stopped.";
            scope.SetState(SessionState.Faulted, faultMsg);
            journal.Record(instance.Value, SessionEventLevel.Error, faultMsg);
            return "idle-gpu-recycle-limit-faulted";
        }

        // Stop ONLY the verified WinDuo-owned streaming host PID (with ownership verification + compensation cleanup).
        if (session.StreamingHostProcessId is int pid && WatchdogOwnershipGuard.CanTerminateProcess(session, pid))
        {
            await scope.SuspendStreamingAsync(reason, cancellationToken);
        }

        GpuResourceReleaseResult releaseResult;
        try
        {
            releaseResult = await gpuMonitor.ReleaseOrphanedGpuResourcesAsync(session, cancellationToken);
        }
        catch (PlatformNotSupportedException ex)
        {
            releaseResult = new GpuResourceReleaseResult(GpuResourceReleaseOutcome.NotImplemented, Note: ex.Message);
        }

        _recovery.RecordIdleGpuRelease(instance.Value, now);
        scope.SetState(SessionState.Degraded, $"Idle GPU released; rearming streaming host after {_policy.EffectiveIdleGpuRearmDelay.TotalSeconds:0.#}s cooldown.");
        journal.Record(
            instance.Value,
            SessionEventLevel.Warning,
            $"Idle GPU cleanup executed ({releaseResult.Outcome}); streaming host will rearm automatically after cooldown: {releaseResult.Note ?? reason}");

        return $"released-idle-gpu:{releaseResult.Outcome}";
    }

    private async Task<string> HandleRearmStreamingHostAsync(
        InstanceName instance,
        SessionExclusiveScope scope,
        SessionHealthReport report,
        CancellationToken cancellationToken)
    {
        string reason = FirstFinding(report.Findings, "Rearming streaming host after idle GPU release.");
        try
        {
            await scope.RestartStreamingHostAsync(reason, cancellationToken);
            _recovery.RecordStreamingRearmed(instance.Value);
            return "rearmed-streaming-host";
        }
#pragma warning disable CA1031 // Rearm failure must not crash the watchdog loop.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            scope.SetState(SessionState.Degraded, $"Failed to rearm streaming host: {ex.Message}");
            journal.Record(instance.Value, SessionEventLevel.Error, $"Failed to rearm streaming host after idle GPU release: {ex.Message}");
            return "rearm-failed";
        }
    }

    private async Task<string> HandleDpiDriftAsync(
        InstanceName instance,
        SessionExclusiveScope scope,
        SessionRuntimeInfo session,
        SessionHealthReport report,
        CancellationToken cancellationToken)
    {
        if (session.WindowsSessionId is not int sid ||
            !WatchdogOwnershipGuard.CanLogoffSession(session, sid) ||
            report.TargetDpiScalePercent is not int targetDpi)
        {
            return "dpi-skipped";
        }

        var result = await platform.NormalizeDpiAsync(sid, targetDpi, cancellationToken);
        if (result.Outcome == DpiNormalizationOutcome.Applied)
        {
            int? updatedDpi = await platform.QueryDpiScaleAsync(sid, cancellationToken);
            scope.UpdateObservedDesktop(session.DesktopAccess, updatedDpi);
            journal.Record(instance.Value, SessionEventLevel.Info, $"Watchdog normalized session {sid} DPI to {updatedDpi ?? targetDpi}% (#154).");
            return "dpi-normalized";
        }

        if (_recovery.TryMarkDpiWarningLogged(instance.Value))
        {
            journal.Record(
                instance.Value,
                SessionEventLevel.Warning,
                $"Watchdog could not normalize DPI to {targetDpi}% ({result.Outcome}: {result.Note ?? "no details"}; #154).");
        }

        return $"dpi-{result.Outcome.ToString().ToLowerInvariant()}";
    }

    private async Task<string> HandleBoundedRecoveryAsync(
        InstanceName instance,
        SessionExclusiveScope scope,
        SessionHealthReport report,
        DateTimeOffset now,
        bool isFullRecovery,
        CancellationToken cancellationToken)
    {
        string reason = FirstFinding(report.Findings, "Session health check failed.");
        var gate = _recovery.CanAttemptRecovery(instance.Value, now);

        if (gate == RecoveryGateDecision.ExhaustedMarkFaulted)
        {
            string faultMsg = $"Exceeded max consecutive recoveries ({_policy.MaxConsecutiveRecoveries}): {reason}";
            scope.SetState(SessionState.Faulted, faultMsg);
            journal.Record(instance.Value, SessionEventLevel.Error, faultMsg);
            return "marked-faulted";
        }

        if (gate == RecoveryGateDecision.WaitForBackoff)
        {
            scope.SetState(SessionState.Degraded, $"Waiting for recovery backoff: {reason}");
            return "backoff-wait";
        }

        _recovery.RecordRecoveryAttempt(instance.Value, now);
        scope.SetState(SessionState.Recovering, reason);

        try
        {
            if (isFullRecovery)
            {
                journal.Record(instance.Value, SessionEventLevel.Warning, $"Watchdog triggering full session recovery: {reason}");
                await scope.RestartAsync(cancellationToken);
                return "recovered-full-session";
            }
            else
            {
                journal.Record(instance.Value, SessionEventLevel.Warning, $"Watchdog restarting streaming host: {reason}");
                await scope.RestartStreamingHostAsync(reason, cancellationToken);
                return "restarted-streaming-host";
            }
        }
#pragma warning disable CA1031 // Watchdog must catch recovery failures to keep monitoring other sessions.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            journal.Record(instance.Value, SessionEventLevel.Error, $"Watchdog recovery attempt failed: {ex.Message}");
            if (_recovery.CanAttemptRecovery(instance.Value, now) == RecoveryGateDecision.ExhaustedMarkFaulted)
            {
                scope.SetState(SessionState.Faulted, $"Recovery failed and max retries reached: {ex.Message}");
                return "recovery-failed-faulted";
            }

            scope.SetState(SessionState.Degraded, $"Recovery attempt failed: {ex.Message}");
            return "recovery-failed";
        }
    }

    private static string? FirstFindingOrNull(IReadOnlyList<string> findings) =>
        findings.Count > 0 ? findings[0] : null;

    private static string FirstFinding(IReadOnlyList<string> findings, string fallback) =>
        findings.Count > 0 ? findings[0] : fallback;
}
