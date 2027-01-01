namespace WinDuo.Core.Watchdog;

public enum RecoveryGateDecision
{
    Allow = 0,
    WaitForBackoff = 1,
    ExhaustedMarkFaulted = 2
}

public sealed record InstanceRecoverySnapshot(
    string InstanceName,
    int ConsecutiveRecoveries,
    int TotalGpuReleases,
    DateTimeOffset? LastRecoveryAttemptUtc,
    DateTimeOffset? CooldownUntilUtc,
    DateTimeOffset? HealthySinceUtc,
    bool StreamingSuspendedForIdleGpu,
    bool StreamingPausedForDesktopHold = false);

/// <summary>
/// Per-instance recovery state machine enforcing bounded retry counts, exponential backoff,
/// healthy-window reset, and deduplicated one-time warnings for unimplemented platform probes.
/// </summary>
public sealed class RecoveryStateMachine(WatchdogPolicyOptions? policy = null)
{
    private readonly WatchdogPolicyOptions _policy = policy ?? WatchdogPolicyOptions.Default;
    private readonly Lock _sync = new();
    private readonly Dictionary<string, InstanceTracker> _trackers = new(StringComparer.OrdinalIgnoreCase);

    public RecoveryGateDecision CanAttemptRecovery(string instanceName, DateTimeOffset nowUtc)
    {
        lock (_sync)
        {
            var tracker = GetOrCreate(instanceName);
            if (tracker.ConsecutiveRecoveries >= _policy.MaxConsecutiveRecoveries)
            {
                return RecoveryGateDecision.ExhaustedMarkFaulted;
            }

            if (tracker.CooldownUntilUtc is DateTimeOffset until && nowUtc < until)
            {
                return RecoveryGateDecision.WaitForBackoff;
            }

            return RecoveryGateDecision.Allow;
        }
    }

    public void RecordRecoveryAttempt(string instanceName, DateTimeOffset nowUtc)
    {
        lock (_sync)
        {
            var tracker = GetOrCreate(instanceName);
            tracker.ConsecutiveRecoveries++;
            tracker.LastRecoveryAttemptUtc = nowUtc;
            tracker.HealthySinceUtc = null;
            tracker.StreamingSuspendedForIdleGpu = false;

            double factor = Math.Pow(2, Math.Max(0, tracker.ConsecutiveRecoveries - 1));
            double backoffMs = Math.Min(
                _policy.EffectiveInitialBackoff.TotalMilliseconds * factor,
                _policy.EffectiveMaxBackoff.TotalMilliseconds);
            tracker.CooldownUntilUtc = nowUtc + TimeSpan.FromMilliseconds(backoffMs);
        }
    }

    public void RecordHealthySample(string instanceName, DateTimeOffset nowUtc)
    {
        lock (_sync)
        {
            var tracker = GetOrCreate(instanceName);
            tracker.HealthySinceUtc ??= nowUtc;

            if (tracker.ConsecutiveRecoveries > 0 &&
                nowUtc - tracker.HealthySinceUtc.Value >= _policy.EffectiveHealthyResetWindow)
            {
                tracker.ConsecutiveRecoveries = 0;
                tracker.CooldownUntilUtc = null;
            }
        }
    }

    public void RecordIdleGpuRelease(string instanceName, DateTimeOffset nowUtc)
    {
        lock (_sync)
        {
            var tracker = GetOrCreate(instanceName);
            tracker.TotalGpuReleases++;
            tracker.IdleGpuRecyclesSinceLastConnect++;
            tracker.StreamingSuspendedForIdleGpu = true;
            tracker.RearmNotBeforeUtc = nowUtc + _policy.EffectiveIdleGpuRearmDelay;
            tracker.HealthySinceUtc = null;
            tracker.LastRecoveryAttemptUtc = nowUtc;
        }
    }

    public bool IsStreamingSuspendedForIdleGpu(string instanceName)
    {
        lock (_sync)
        {
            return _trackers.TryGetValue(instanceName, out var tracker) && tracker.StreamingSuspendedForIdleGpu;
        }
    }

    public bool IsReadyToRearmStreamingHost(string instanceName, DateTimeOffset nowUtc)
    {
        lock (_sync)
        {
            return _trackers.TryGetValue(instanceName, out var tracker) &&
                   tracker.StreamingSuspendedForIdleGpu &&
                   tracker.RearmNotBeforeUtc is DateTimeOffset at &&
                   nowUtc >= at;
        }
    }

    public bool HasExceededIdleGpuRecycleLimit(string instanceName)
    {
        lock (_sync)
        {
            return _trackers.TryGetValue(instanceName, out var tracker) &&
                   tracker.IdleGpuRecyclesSinceLastConnect >= _policy.MaxIdleGpuRecyclesWithoutClient;
        }
    }

    public void RecordStreamingRearmed(string instanceName)
    {
        lock (_sync)
        {
            if (_trackers.TryGetValue(instanceName, out var tracker))
            {
                tracker.StreamingSuspendedForIdleGpu = false;
                tracker.RearmNotBeforeUtc = null;
            }
        }
    }

    public void RecordDesktopHoldPause(string instanceName)
    {
        lock (_sync)
        {
            var tracker = GetOrCreate(instanceName);
            tracker.StreamingPausedForDesktopHold = true;
            tracker.HealthySinceUtc = null;
        }
    }

    public bool IsStreamingPausedForDesktopHold(string instanceName)
    {
        lock (_sync)
        {
            return _trackers.TryGetValue(instanceName, out var tracker) && tracker.StreamingPausedForDesktopHold;
        }
    }

    public void RecordDesktopHoldResumed(string instanceName)
    {
        lock (_sync)
        {
            if (_trackers.TryGetValue(instanceName, out var tracker))
            {
                tracker.StreamingPausedForDesktopHold = false;
            }
        }
    }

    public void RecordClientConnected(string instanceName)
    {
        lock (_sync)
        {
            if (_trackers.TryGetValue(instanceName, out var tracker))
            {
                tracker.StreamingSuspendedForIdleGpu = false;
                tracker.RearmNotBeforeUtc = null;
                tracker.IdleGpuRecyclesSinceLastConnect = 0;
            }
        }
    }

    public bool TryMarkDpiWarningLogged(string instanceName)
    {
        lock (_sync)
        {
            var tracker = GetOrCreate(instanceName);
            if (tracker.DpiNotImplementedWarned)
            {
                return false;
            }

            tracker.DpiNotImplementedWarned = true;
            return true;
        }
    }

    public bool TryMarkUnknownTelemetryWarningLogged(string instanceName)
    {
        lock (_sync)
        {
            var tracker = GetOrCreate(instanceName);
            if (tracker.UnknownTelemetryWarned)
            {
                return false;
            }

            tracker.UnknownTelemetryWarned = true;
            return true;
        }
    }

    public void Reset(string instanceName)
    {
        lock (_sync)
        {
            _trackers.Remove(instanceName);
        }
    }

    public InstanceRecoverySnapshot? GetSnapshot(string instanceName)
    {
        lock (_sync)
        {
            return _trackers.TryGetValue(instanceName, out var t)
                ? new InstanceRecoverySnapshot(
                    instanceName,
                    t.ConsecutiveRecoveries,
                    t.TotalGpuReleases,
                    t.LastRecoveryAttemptUtc,
                    t.CooldownUntilUtc,
                    t.HealthySinceUtc,
                    t.StreamingSuspendedForIdleGpu,
                    t.StreamingPausedForDesktopHold)
                : null;
        }
    }

    private InstanceTracker GetOrCreate(string instanceName)
    {
        if (!_trackers.TryGetValue(instanceName, out var tracker))
        {
            tracker = new InstanceTracker();
            _trackers[instanceName] = tracker;
        }

        return tracker;
    }

    private sealed class InstanceTracker
    {
        public int ConsecutiveRecoveries { get; set; }
        public int TotalGpuReleases { get; set; }
        public int IdleGpuRecyclesSinceLastConnect { get; set; }
        public DateTimeOffset? LastRecoveryAttemptUtc { get; set; }
        public DateTimeOffset? CooldownUntilUtc { get; set; }
        public DateTimeOffset? HealthySinceUtc { get; set; }
        public DateTimeOffset? RearmNotBeforeUtc { get; set; }
        public bool StreamingSuspendedForIdleGpu { get; set; }
        public bool StreamingPausedForDesktopHold { get; set; }
        public bool DpiNotImplementedWarned { get; set; }
        public bool UnknownTelemetryWarned { get; set; }
    }
}
