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
/// Orchestrates periodic health checks, idle GPU cleanup, DPI normalization checks, and bounded
/// recovery for WinDuo-managed sessions. Strictly enforces <see cref="WatchdogOwnershipGuard"/>
/// so it never touches processes or Windows sessions that WinDuo did not create.
/// </summary>
public sealed class GpuWatchdogEngine(
    SessionOrchestrator orchestrator,
    ISessionPlatform platform,
    IProcessRunner processRunner,
    IGpuMonitor gpuMonitor,
    SessionEventJournal journal,
    WatchdogPolicyOptions? policy = null,
    TimeProvider? timeProvider = null)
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

            var outcome = await InspectAndActAsync(instance, session, profile, cancellationToken);
            outcomes.Add(outcome);
        }

        return new WatchdogCycleSummary(_time.GetUtcNow(), outcomes);
    }

    private async Task<WatchdogSessionOutcome> InspectAndActAsync(
        InstanceName instance,
        SessionRuntimeInfo session,
        SessionProfile profile,
        CancellationToken cancellationToken)
    {
        DateTimeOffset now = _time.GetUtcNow();

        // 1. Check liveness of WinDuo-owned processes only.
        bool? rdpAlive = session.RdpClientProcessId is int rdpPid && WatchdogOwnershipGuard.CanTerminateProcess(session, rdpPid)
            ? await processRunner.IsRunningAsync(rdpPid, cancellationToken)
            : null;

        bool? streamingAlive = session.StreamingHostProcessId is int streamPid && WatchdogOwnershipGuard.CanTerminateProcess(session, streamPid)
            ? await processRunner.IsRunningAsync(streamPid, cancellationToken)
            : null;

        // 2. Query desktop access and DPI for WinDuo-owned session only.
        DesktopAccessState desktopAccess = session.DesktopAccess;
        int? observedDpi = session.ActiveDpiScalePercent;
        if (session.WindowsSessionId is int sid && WatchdogOwnershipGuard.CanLogoffSession(session, sid))
        {
            desktopAccess = await platform.QueryDesktopAccessAsync(sid, cancellationToken);
            observedDpi = await platform.QueryDpiScaleAsync(sid, cancellationToken);
            orchestrator.UpdateObservedDesktop(instance, desktopAccess, observedDpi);
        }

        // 3. Sample GPU telemetry (honest handling if not implemented or unsupported).
        GpuSessionTelemetry telemetry = await SampleGpuSafeAsync(session, now, cancellationToken);
        if (telemetry.ClientConnected is bool connected)
        {
            orchestrator.ReportClientConnection(instance, connected);
            if (connected)
            {
                _recovery.ClearIdleGpuSuspension(instance.Value);
            }

            // Refresh snapshot so LastClientDisconnectUtc reflects the updated connection transition.
            session = orchestrator.GetSession(instance) ?? session;
        }

        bool suspendedForIdleGpu = _recovery.IsStreamingSuspendedForIdleGpu(instance.Value);
        var observation = new SessionHealthObservation(
            Session: session,
            Profile: profile,
            RdpProcessAlive: rdpAlive,
            StreamingHostAlive: streamingAlive,
            DesktopAccess: desktopAccess,
            ObservedDpiScalePercent: observedDpi,
            Telemetry: telemetry,
            StreamingIntentionallySuspended: suspendedForIdleGpu,
            ObservedAtUtc: now);

        var report = SessionHealthEvaluator.Evaluate(observation, _policy);
        string actionTaken = await ExecuteActionAsync(instance, session, report, now, cancellationToken);

        return new WatchdogSessionOutcome(
            instance.Value,
            report.Status,
            report.RecommendedAction,
            actionTaken,
            report.Findings);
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
                        orchestrator.SetState(instance, SessionState.Running);
                    }
                }

                return "none";

            case WatchdogRecommendedAction.HoldForDesktopUnlock:
                orchestrator.SetState(instance, SessionState.Degraded, FirstFindingOrNull(report.Findings));
                journal.Record(instance.Value, SessionEventLevel.Warning, FirstFinding(report.Findings, "Desktop locked; holding recovery (#101)."));
                return "held-desktop-lock";

            case WatchdogRecommendedAction.PauseForSecureDesktop:
                journal.Record(instance.Value, SessionEventLevel.Info, FirstFinding(report.Findings, "Secure Desktop (UAC) active; capture paused (#101)."));
                return "paused-secure-desktop";

            case WatchdogRecommendedAction.NormalizeDpi:
                return await HandleDpiDriftAsync(instance, session, report, cancellationToken);

            case WatchdogRecommendedAction.ReleaseIdleGpu:
                return await HandleIdleGpuReleaseAsync(instance, session, report, now, cancellationToken);

            case WatchdogRecommendedAction.RestartStreamingHost:
                return await HandleBoundedRecoveryAsync(
                    instance,
                    report,
                    now,
                    isFullRecovery: false,
                    cancellationToken);

            case WatchdogRecommendedAction.FullSessionRecovery:
                return await HandleBoundedRecoveryAsync(
                    instance,
                    report,
                    now,
                    isFullRecovery: true,
                    cancellationToken);

            default:
                return "none";
        }
    }

    private async Task<string> HandleIdleGpuReleaseAsync(
        InstanceName instance,
        SessionRuntimeInfo session,
        SessionHealthReport report,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        string reason = FirstFinding(report.Findings, "Idle GPU/encoder allocated after client disconnect.");

        // Only stop the WinDuo-tracked streaming host PID.
        if (session.StreamingHostProcessId is int pid && WatchdogOwnershipGuard.CanTerminateProcess(session, pid))
        {
            await orchestrator.SuspendStreamingAsync(instance, reason, cancellationToken);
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
        orchestrator.SetState(instance, SessionState.Degraded, $"Idle GPU released: {reason}");
        journal.Record(
            instance.Value,
            SessionEventLevel.Warning,
            $"Idle GPU cleanup executed ({releaseResult.Outcome}): {releaseResult.Note ?? reason}");

        return $"released-idle-gpu:{releaseResult.Outcome}";
    }

    private async Task<string> HandleDpiDriftAsync(
        InstanceName instance,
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
            orchestrator.UpdateObservedDesktop(instance, session.DesktopAccess, updatedDpi);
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
            orchestrator.SetState(instance, SessionState.Faulted, faultMsg);
            journal.Record(instance.Value, SessionEventLevel.Error, faultMsg);
            return "marked-faulted";
        }

        if (gate == RecoveryGateDecision.WaitForBackoff)
        {
            orchestrator.SetState(instance, SessionState.Degraded, $"Waiting for recovery backoff: {reason}");
            return "backoff-wait";
        }

        _recovery.RecordRecoveryAttempt(instance.Value, now);
        orchestrator.SetState(instance, SessionState.Recovering, reason);

        try
        {
            if (isFullRecovery)
            {
                journal.Record(instance.Value, SessionEventLevel.Warning, $"Watchdog triggering full session recovery: {reason}");
                await orchestrator.RestartAsync(instance, cancellationToken);
                return "recovered-full-session";
            }
            else
            {
                journal.Record(instance.Value, SessionEventLevel.Warning, $"Watchdog restarting streaming host: {reason}");
                await orchestrator.RestartStreamingHostAsync(instance, reason, cancellationToken);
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
                orchestrator.SetState(instance, SessionState.Faulted, $"Recovery failed and max retries reached: {ex.Message}");
                return "recovery-failed-faulted";
            }

            orchestrator.SetState(instance, SessionState.Degraded, $"Recovery attempt failed: {ex.Message}");
            return "recovery-failed";
        }
    }

    private static string? FirstFindingOrNull(IReadOnlyList<string> findings) =>
        findings.Count > 0 ? findings[0] : null;

    private static string FirstFinding(IReadOnlyList<string> findings, string fallback) =>
        findings.Count > 0 ? findings[0] : fallback;
}
