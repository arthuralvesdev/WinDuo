using System.Collections.Concurrent;
using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;

namespace WinDuo.Core.Services;

public sealed record OrchestratorOptions(
    string RdpClientExecutable,
    string StreamingHostConfigRoot,
    TimeSpan ProcessStopTimeout,
    bool LogoffOnStop = true);

public sealed class SessionStartException : Exception
{
    public SessionStartException()
    {
    }

    public SessionStartException(string message)
        : base(message)
    {
    }

    public SessionStartException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Exclusive per-instance execution scope passed to <see cref="SessionOrchestrator.ExecuteExclusiveAsync{T}"/>.
/// Guarantees that watchdog decisions and lifecycle commands (<c>start</c>, <c>stop</c>, <c>recover</c>)
/// for the same instance are serialized without re-entrant deadlocks.
/// </summary>
public sealed class SessionExclusiveScope
{
    private readonly SessionOrchestrator _orchestrator;
    private readonly InstanceName _instance;

    internal SessionExclusiveScope(SessionOrchestrator orchestrator, InstanceName instance)
    {
        _orchestrator = orchestrator;
        _instance = instance;
    }

    public SessionRuntimeInfo? CurrentSession => _orchestrator.GetSession(_instance);

    public SessionProfile? Profile => _orchestrator.GetProfile(_instance);

    public Task<SessionRuntimeInfo> StartAsync(SessionProfile profile, CancellationToken cancellationToken = default) =>
        _orchestrator.StartCoreAsync(profile, cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken = default) =>
        _orchestrator.StopCoreAsync(_instance, cancellationToken);

    public Task<SessionRuntimeInfo> RestartAsync(CancellationToken cancellationToken = default) =>
        _orchestrator.RestartCoreAsync(_instance, cancellationToken);

    public Task<ProcessStopOutcome> SuspendStreamingAsync(string reason, CancellationToken cancellationToken = default) =>
        _orchestrator.SuspendStreamingCoreAsync(_instance, reason, cancellationToken);

    public Task<SessionRuntimeInfo> RestartStreamingHostAsync(string reason, CancellationToken cancellationToken = default) =>
        _orchestrator.RestartStreamingHostCoreAsync(_instance, reason, cancellationToken);

    public void SetState(SessionState state, string? error = null) =>
        _orchestrator.SetState(_instance, state, error);

    public void ReportClientConnection(bool connected) =>
        _orchestrator.ReportClientConnection(_instance, connected);

    public void UpdateObservedDesktop(DesktopAccessState access, int? dpi) =>
        _orchestrator.UpdateObservedDesktop(_instance, access, dpi);
}

/// <summary>
/// Owns the lifecycle of every <c>winduo-*</c> instance:
/// network → RDP client → Windows session → desktop-access check (#101) → DPI (#154) →
/// streaming host → optional session hooks (controllers, #162).
/// Every completed step registers a keyed compensation so failures roll back in reverse order,
/// streaming-host restarts replace (rather than accumulate) the previous PID compensation,
/// every process termination uses verified ownership checks, and all lifecycle mutations for
/// an instance are serialized via a per-instance async gate.
/// </summary>
public sealed class SessionOrchestrator
{
    private const string StreamingHostCompensationKey = "streaming-host";

    private readonly PortAllocator _ports;
    private readonly ISessionPlatform _platform;
    private readonly IProcessRunner _processes;
    private readonly IRdpClientAdapter _rdp;
    private readonly IStreamingHostAdapter _streaming;
    private readonly ICredentialStore _credentials;
    private readonly IWindowsAccountManager? _accounts;
    private readonly IHostProbe? _hostProbe;
    private readonly OrchestratorOptions _options;
    private readonly SessionEventJournal _journal;
    private readonly TimeProvider _time;
    private readonly IReadOnlyList<ISessionLifecycleHook> _hooks;
    private readonly Lock _sync = new();
    private readonly Dictionary<string, SessionEntry> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _instanceGates = new(StringComparer.OrdinalIgnoreCase);

    public SessionOrchestrator(
        PortAllocator ports,
        ISessionPlatform platform,
        IProcessRunner processes,
        IRdpClientAdapter rdp,
        IStreamingHostAdapter streaming,
        ICredentialStore credentials,
        OrchestratorOptions options,
        SessionEventJournal journal,
        TimeProvider? timeProvider = null,
        IEnumerable<ISessionLifecycleHook>? hooks = null,
        IWindowsAccountManager? accountManager = null,
        IHostProbe? hostProbe = null)
    {
        _ports = ports;
        _platform = platform;
        _processes = processes;
        _rdp = rdp;
        _streaming = streaming;
        _credentials = credentials;
        _accounts = accountManager;
        _hostProbe = hostProbe;
        _options = options;
        _journal = journal;
        _time = timeProvider ?? TimeProvider.System;
        _hooks = hooks?.ToList() ?? [];
    }

    public SessionEventJournal Journal => _journal;

    public IReadOnlyList<SessionRuntimeInfo> ListSessions()
    {
        lock (_sync)
        {
            return _entries.Values.Select(e => e.Snapshot()).OrderBy(s => s.InstanceName, StringComparer.Ordinal).ToList();
        }
    }

    public SessionRuntimeInfo? GetSession(InstanceName instance)
    {
        lock (_sync)
        {
            return _entries.TryGetValue(instance.Value, out var e) ? e.Snapshot() : null;
        }
    }

    public SessionProfile? GetProfile(InstanceName instance)
    {
        lock (_sync)
        {
            return _entries.TryGetValue(instance.Value, out var e) ? e.Profile : null;
        }
    }

    /// <summary>
    /// Runs <paramref name="action"/> under the per-instance lifecycle lock, serialized with
    /// <see cref="StartAsync"/>, <see cref="StopAsync"/>, <see cref="RestartAsync"/>,
    /// <see cref="SuspendStreamingAsync"/>, and <see cref="RestartStreamingHostAsync"/>.
    /// </summary>
    public async Task<T> ExecuteExclusiveAsync<T>(
        InstanceName instance,
        Func<SessionExclusiveScope, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        var gate = GetGate(instance);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var scope = new SessionExclusiveScope(this, instance);
            return await action(scope, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    public Task<SessionRuntimeInfo> StartAsync(SessionProfile profile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var instance = InstanceName.Parse(profile.Name);
        return ExecuteExclusiveAsync(instance, (scope, ct) => scope.StartAsync(profile, ct), cancellationToken);
    }

    public Task StopAsync(InstanceName instance, CancellationToken cancellationToken = default) =>
        ExecuteExclusiveAsync(instance, async (scope, ct) =>
        {
            await scope.StopAsync(ct);
            return true;
        }, cancellationToken);

    /// <summary>Full stop + start using the last known profile. Used by the CLI and the recovery engine.</summary>
    public Task<SessionRuntimeInfo> RestartAsync(InstanceName instance, CancellationToken cancellationToken = default) =>
        ExecuteExclusiveAsync(instance, (scope, ct) => scope.RestartAsync(ct), cancellationToken);

    /// <summary>Stops only the streaming host process (frees the encoder/GPU) while keeping the Windows session alive.</summary>
    public Task<ProcessStopOutcome> SuspendStreamingAsync(InstanceName instance, string reason, CancellationToken cancellationToken = default) =>
        ExecuteExclusiveAsync(instance, (scope, ct) => scope.SuspendStreamingAsync(reason, ct), cancellationToken);

    /// <summary>
    /// Restarts only the streaming host process inside an already-running Windows session without
    /// logging off the user session. Used by the GPU watchdog when Sunshine crashes, stalls, or
    /// rearms after idle GPU release.
    /// </summary>
    public Task<SessionRuntimeInfo> RestartStreamingHostAsync(
        InstanceName instance,
        string reason,
        CancellationToken cancellationToken = default) =>
        ExecuteExclusiveAsync(instance, (scope, ct) => scope.RestartStreamingHostAsync(reason, ct), cancellationToken);

    internal async Task<SessionRuntimeInfo> StartCoreAsync(SessionProfile profile, CancellationToken cancellationToken)
    {
        var instance = InstanceName.Parse(profile.Name);
        if (!_platform.IsSupportedOnCurrentOs)
        {
            throw new PlatformNotSupportedException("WinDuo sessions can only be started on Windows 11.");
        }

        if (_hostProbe is not null)
        {
            var hostCaps = await _hostProbe.ProbeAsync(cancellationToken);
            var preflight = MultiRdpPreflightPolicy.Evaluate(hostCaps.MultiRdp);
            if (!preflight.Allowed)
            {
                _journal.Record(instance.Value, SessionEventLevel.Error, preflight.Message);
                throw new SessionStartException(preflight.Message);
            }

            if (!string.IsNullOrWhiteSpace(preflight.Warning))
            {
                _journal.Record(instance.Value, SessionEventLevel.Warning, preflight.Warning);
            }
        }

        SessionEntry entry;
        lock (_sync)
        {
            if (_entries.TryGetValue(instance.Value, out var existing) &&
                existing.State is not (SessionState.Stopped or SessionState.Faulted))
            {
                throw new InvalidOperationException($"Instance '{instance}' is already {existing.State}.");
            }

            entry = new SessionEntry(instance, profile) { State = SessionState.Starting };
            _entries[instance.Value] = entry;
        }

        var compensations = new List<CompensationStep>();
        string step = "allocate network";
        try
        {
            _journal.Record(instance.Value, SessionEventLevel.Info, "Starting session.");

            var network = _ports.Allocate(instance);
            AddCompensation(compensations, "network", "release network", () => { _ports.Release(instance); return Task.CompletedTask; });
            entry.Network = network;

            step = "load credentials";
            var password = await _credentials.GetOrCreatePasswordAsync(profile.WindowsAccountName, cancellationToken);

            if (_accounts is not null)
            {
                step = "ensure managed Windows account";
                var accountInstance = InstanceName.Parse(profile.WindowsAccountName);
                await _accounts.EnsureManagedAccountAsync(accountInstance, password, cancellationToken);
            }

            step = $"start {_rdp.DependencyName}";
            var rdpSpec = _rdp.BuildHeadlessConnectSpec(profile, network, _options.RdpClientExecutable, password);
            var rdpProcess = await _processes.StartAsync(rdpSpec, cancellationToken);
            AddCompensation(compensations, "rdp-client", "stop RDP client", () => StopProcessVerifiedAsync(instance, rdpProcess, "stop RDP client", CancellationToken.None));
            entry.RdpClientProcess = rdpProcess;

            step = "wait for Windows session";
            var handle = await _platform.EnsureSessionAsync(new SessionLaunchRequest(instance, profile, network), cancellationToken);
            if (_options.LogoffOnStop)
            {
                AddCompensation(compensations, "logoff", "log off session", () => _platform.LogoffSessionAsync(handle.WindowsSessionId, CancellationToken.None));
            }

            entry.WindowsSessionId = handle.WindowsSessionId;
            entry.AgentIntegrity = handle.AgentIntegrity;

            step = "check desktop access";
            var access = await _platform.QueryDesktopAccessAsync(handle.WindowsSessionId, cancellationToken);
            entry.DesktopAccess = access;
            var decision = UacAndLockPolicyGuard.Evaluate(access, handle.AgentIntegrity);
            if (decision.Action is DesktopAccessAction.FlagIntegrityBoundaryWarning)
            {
                _journal.Record(instance.Value, SessionEventLevel.Warning, decision.Guidance);
            }
            else if (decision.Action is not DesktopAccessAction.Proceed)
            {
                throw new SessionStartException(decision.Guidance);
            }

            step = "normalize DPI";
            await ApplyDpiPolicyAsync(entry, handle.WindowsSessionId, cancellationToken);

            step = $"start {_streaming.DependencyName}";
            string configDir = Path.Combine(_options.StreamingHostConfigRoot, instance.Value);
            var streamingSpec = await _streaming.BuildLaunchSpecAsync(profile, network, handle.WindowsSessionId, configDir, cancellationToken);
            if (profile.CpuAffinity.Enabled)
            {
                streamingSpec = streamingSpec with { ProcessorAffinityMask = profile.CpuAffinity.ProcessorMask };
            }

            var streamingProcess = await _processes.StartAsync(streamingSpec, cancellationToken);
            AddCompensation(
                compensations,
                StreamingHostCompensationKey,
                "stop streaming host",
                () => StopProcessVerifiedAsync(instance, streamingProcess, "stop streaming host", CancellationToken.None));
            entry.StreamingHostProcess = streamingProcess;

            foreach (var hook in _hooks)
            {
                step = $"hook {hook.Name}";
                var context = new SessionHookContext(instance, profile, handle.WindowsSessionId, network);
                await hook.OnSessionStartedAsync(context, cancellationToken);
                AddCompensation(compensations, $"hook:{hook.Name}", $"undo hook {hook.Name}", () => hook.OnSessionStoppingAsync(context, CancellationToken.None));
            }

            lock (_sync)
            {
                entry.State = SessionState.Running;
                entry.StartedAtUtc = _time.GetUtcNow();
                entry.LastError = null;
                entry.Compensations = compensations;
            }

            _journal.Record(instance.Value, SessionEventLevel.Info, $"Running in Windows session {handle.WindowsSessionId} on {network.LoopbackAddress}, Sunshine base port {network.SunshineBasePort}.");
            return entry.Snapshot();
        }
        catch (Exception ex)
        {
            _journal.Record(instance.Value, SessionEventLevel.Error, $"Start failed at '{step}': {ex.Message}. Rolling back.");
            await RunCompensationsAsync(instance, compensations);
            lock (_sync)
            {
                entry.ResetRuntime();
                entry.State = SessionState.Faulted;
                entry.LastError = $"{step}: {ex.Message}";
            }

            if (ex is SessionStartException or OperationCanceledException)
            {
                throw;
            }

            throw new SessionStartException($"Failed to start '{instance}' at step '{step}': {ex.Message}", ex);
        }
    }

    internal async Task StopCoreAsync(InstanceName instance, CancellationToken cancellationToken)
    {
        SessionEntry? entry;
        List<CompensationStep> compensations;
        lock (_sync)
        {
            if (!_entries.TryGetValue(instance.Value, out entry))
            {
                throw new KeyNotFoundException($"Unknown instance '{instance}'.");
            }

            if (entry.State is SessionState.Stopped)
            {
                return;
            }

            entry.State = SessionState.Stopping;
            compensations = entry.Compensations;
            entry.Compensations = [];
        }

        cancellationToken.ThrowIfCancellationRequested();
        _journal.Record(instance.Value, SessionEventLevel.Info, "Stopping session.");
        await RunCompensationsAsync(instance, compensations);
        lock (_sync)
        {
            entry.ResetRuntime();
            entry.State = SessionState.Stopped;
        }

        _journal.Record(instance.Value, SessionEventLevel.Info, "Stopped.");
    }

    internal async Task<SessionRuntimeInfo> RestartCoreAsync(InstanceName instance, CancellationToken cancellationToken)
    {
        var profile = GetProfile(instance) ?? throw new KeyNotFoundException($"Unknown instance '{instance}'.");
        await StopCoreAsync(instance, cancellationToken);
        return await StartCoreAsync(profile, cancellationToken);
    }

    internal async Task<ProcessStopOutcome> SuspendStreamingCoreAsync(InstanceName instance, string reason, CancellationToken cancellationToken)
    {
        ManagedProcessHandle? handle;
        lock (_sync)
        {
            if (!_entries.TryGetValue(instance.Value, out var entry))
            {
                throw new KeyNotFoundException($"Unknown instance '{instance}'.");
            }

            handle = entry.StreamingHostProcess;
        }

        if (handle is null)
        {
            return ProcessStopOutcome.AlreadyExited;
        }

        var outcome = await StopProcessVerifiedAsync(instance, handle, "suspend streaming host", cancellationToken);
        lock (_sync)
        {
            if (_entries.TryGetValue(instance.Value, out var entry) &&
                entry.StreamingHostProcess?.ProcessId == handle.ProcessId)
            {
                entry.StreamingHostProcess = null;
                RemoveCompensation(entry.Compensations, StreamingHostCompensationKey);
            }
        }

        if (outcome == ProcessStopOutcome.Stopped)
        {
            _journal.Record(instance.Value, SessionEventLevel.Warning, $"Streaming host stopped: {reason}");
        }

        return outcome;
    }

    internal async Task<SessionRuntimeInfo> RestartStreamingHostCoreAsync(
        InstanceName instance,
        string reason,
        CancellationToken cancellationToken)
    {
        SessionEntry entry;
        ManagedProcessHandle? oldHandle;
        int sessionId;
        NetworkAllocation network;
        SessionProfile profile;

        lock (_sync)
        {
            if (!_entries.TryGetValue(instance.Value, out entry!))
            {
                throw new KeyNotFoundException($"Unknown instance '{instance}'.");
            }

            if (entry.State is SessionState.Stopped or SessionState.Stopping)
            {
                throw new InvalidOperationException($"Cannot restart streaming host for '{instance}' while session is {entry.State}.");
            }

            if (entry.WindowsSessionId is not int sid || entry.Network is null)
            {
                throw new InvalidOperationException($"Cannot restart streaming host for '{instance}': Windows session or network allocation is missing.");
            }

            oldHandle = entry.StreamingHostProcess;
            sessionId = sid;
            network = entry.Network;
            profile = entry.Profile;
            entry.State = SessionState.Recovering;
        }

        if (oldHandle is not null)
        {
            await StopProcessVerifiedAsync(instance, oldHandle, "stop previous streaming host", cancellationToken);
            lock (_sync)
            {
                if (entry.StreamingHostProcess?.ProcessId == oldHandle.ProcessId)
                {
                    entry.StreamingHostProcess = null;
                }

                // Always remove the old PID compensation so StopAsync can never touch a reused PID.
                RemoveCompensation(entry.Compensations, StreamingHostCompensationKey);
            }
        }

        string configDir = Path.Combine(_options.StreamingHostConfigRoot, instance.Value);
        var streamingSpec = await _streaming.BuildLaunchSpecAsync(profile, network, sessionId, configDir, cancellationToken);
        if (profile.CpuAffinity.Enabled)
        {
            streamingSpec = streamingSpec with { ProcessorAffinityMask = profile.CpuAffinity.ProcessorMask };
        }

        var streamingProcess = await _processes.StartAsync(streamingSpec, cancellationToken);
        lock (_sync)
        {
            entry.StreamingHostProcess = streamingProcess;
            entry.State = SessionState.Running;
            entry.LastError = null;
            RemoveCompensation(entry.Compensations, StreamingHostCompensationKey);
            AddCompensation(
                entry.Compensations,
                StreamingHostCompensationKey,
                "stop streaming host",
                () => StopProcessVerifiedAsync(instance, streamingProcess, "stop streaming host", CancellationToken.None));
        }

        _journal.Record(instance.Value, SessionEventLevel.Info, $"Streaming host restarted (PID {streamingProcess.ProcessId}): {reason}");
        return entry.Snapshot();
    }

    public void ReportClientConnection(InstanceName instance, bool connected)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(instance.Value, out var entry))
            {
                return;
            }

            if (entry.ClientConnected && !connected)
            {
                entry.LastClientDisconnectUtc = _time.GetUtcNow();
            }

            entry.ClientConnected = connected;
        }
    }

    public void SetState(InstanceName instance, SessionState state, string? error = null)
    {
        lock (_sync)
        {
            if (_entries.TryGetValue(instance.Value, out var entry))
            {
                entry.State = state;
                if (error is not null)
                {
                    entry.LastError = error;
                }
            }
        }
    }

    public void UpdateObservedDesktop(InstanceName instance, DesktopAccessState access, int? dpi)
    {
        lock (_sync)
        {
            if (_entries.TryGetValue(instance.Value, out var entry))
            {
                entry.DesktopAccess = access;
                entry.ActiveDpi = dpi;
            }
        }
    }

    private SemaphoreSlim GetGate(InstanceName instance) =>
        _instanceGates.GetOrAdd(instance.Value, _ => new SemaphoreSlim(1, 1));

    private async Task<ProcessStopOutcome> StopProcessVerifiedAsync(
        InstanceName instance,
        ManagedProcessHandle handle,
        string stepName,
        CancellationToken cancellationToken)
    {
        var outcome = await _processes.StopVerifiedAsync(handle, _options.ProcessStopTimeout, cancellationToken);
        if (outcome == ProcessStopOutcome.RefusedOwnershipMismatch)
        {
            _journal.Record(
                instance.Value,
                SessionEventLevel.Warning,
                $"Refused '{stepName}' for PID {handle.ProcessId}: process ownership check failed (possible PID reuse).");
        }

        return outcome;
    }

    private async Task ApplyDpiPolicyAsync(SessionEntry entry, int sessionId, CancellationToken cancellationToken)
    {
        int? observed = await _platform.QueryDpiScaleAsync(sessionId, cancellationToken);
        if (observed is null)
        {
            entry.ActiveDpi = null;
            _journal.Record(
                entry.Instance.Value,
                SessionEventLevel.Warning,
                $"DPI scale for session {sessionId} is unknown/unreadable; #154 safeguard cannot confirm 100% scaling.");
            return;
        }

        var eval = DpiNormalizationPolicy.Evaluate(entry.Profile, observed.Value);
        if (eval.RequiresNormalization)
        {
            _journal.Record(entry.Instance.Value, SessionEventLevel.Info, eval.Reason);
            var normResult = await _platform.NormalizeDpiAsync(sessionId, eval.TargetDpiScalePercent, cancellationToken);
            if (normResult.Outcome == DpiNormalizationOutcome.NotImplemented)
            {
                _journal.Record(
                    entry.Instance.Value,
                    SessionEventLevel.Warning,
                    $"Runtime DPI normalization is not implemented ({normResult.Note ?? "no platform implementation"}); session remains at {observed.Value}% (#154 risk).");
            }
            else if (normResult.Outcome == DpiNormalizationOutcome.Failed)
            {
                _journal.Record(
                    entry.Instance.Value,
                    SessionEventLevel.Warning,
                    $"Runtime DPI normalization failed ({normResult.Note ?? "unknown error"}); session remains at {observed.Value}% (#154 risk).");
            }
            else
            {
                observed = await _platform.QueryDpiScaleAsync(sessionId, cancellationToken);
                if (observed != eval.TargetDpiScalePercent)
                {
                    string observedText = observed?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown";
                    _journal.Record(entry.Instance.Value, SessionEventLevel.Warning, $"DPI still {observedText}% after normalization to {eval.TargetDpiScalePercent}%; black-screen risk (#154).");
                }
            }
        }
        else if (eval.HighRiskForBlackScreen)
        {
            _journal.Record(entry.Instance.Value, SessionEventLevel.Warning, eval.Reason);
        }

        entry.ActiveDpi = observed;
    }

    private async Task RunCompensationsAsync(InstanceName instance, List<CompensationStep> compensations)
    {
        for (int i = compensations.Count - 1; i >= 0; i--)
        {
            var c = compensations[i];
            try
            {
                await c.Undo();
            }
#pragma warning disable CA1031 // Rollback is best-effort: one failing step must not block the rest.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _journal.Record(instance.Value, SessionEventLevel.Error, $"Cleanup step '{c.Step}' failed: {ex.Message}");
            }
        }
    }

    private static void AddCompensation(List<CompensationStep> list, string key, string step, Func<Task> undo)
    {
        RemoveCompensation(list, key);
        list.Add(new CompensationStep(key, step, undo));
    }

    private static void RemoveCompensation(List<CompensationStep> list, string key) =>
        list.RemoveAll(c => string.Equals(c.Key, key, StringComparison.Ordinal));

    private sealed record CompensationStep(string Key, string Step, Func<Task> Undo);

    private sealed class SessionEntry(InstanceName instance, SessionProfile profile)
    {
        public InstanceName Instance { get; } = instance;
        public SessionProfile Profile { get; } = profile;
        public SessionState State { get; set; }
        public NetworkAllocation? Network { get; set; }
        public int? WindowsSessionId { get; set; }
        public ManagedProcessHandle? RdpClientProcess { get; set; }
        public ManagedProcessHandle? StreamingHostProcess { get; set; }
        public DesktopAccessState DesktopAccess { get; set; } = DesktopAccessState.Disconnected;
        public SessionIntegrityLevel AgentIntegrity { get; set; }
        public int? ActiveDpi { get; set; }
        public bool ClientConnected { get; set; }
        public DateTimeOffset? StartedAtUtc { get; set; }
        public DateTimeOffset? LastClientDisconnectUtc { get; set; }
        public string? LastError { get; set; }
        public List<CompensationStep> Compensations { get; set; } = [];

        public void ResetRuntime()
        {
            Network = null;
            WindowsSessionId = null;
            RdpClientProcess = null;
            StreamingHostProcess = null;
            DesktopAccess = DesktopAccessState.Disconnected;
            ClientConnected = false;
            StartedAtUtc = null;
            Compensations = [];
        }

        public SessionRuntimeInfo Snapshot() => new(
            Instance.Value, State, WindowsSessionId, Network, RdpClientProcess?.ProcessId, StreamingHostProcess?.ProcessId,
            DesktopAccess, AgentIntegrity, ActiveDpi, ClientConnected, StartedAtUtc, LastClientDisconnectUtc, LastError);
    }
}

public sealed record SessionHookContext(
    InstanceName Instance,
    SessionProfile Profile,
    int WindowsSessionId,
    NetworkAllocation Network);

/// <summary>Extension point for per-session resources such as controllers or audio routing.</summary>
public interface ISessionLifecycleHook
{
    string Name { get; }
    Task OnSessionStartedAsync(SessionHookContext context, CancellationToken cancellationToken);
    Task OnSessionStoppingAsync(SessionHookContext context, CancellationToken cancellationToken);
}
