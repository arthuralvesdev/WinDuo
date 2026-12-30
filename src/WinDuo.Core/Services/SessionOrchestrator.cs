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
/// Owns the lifecycle of every <c>winduo-*</c> instance:
/// network → RDP client → Windows session → desktop-access check (#101) → DPI (#154) →
/// streaming host → optional session hooks (controllers, #162). Every completed step registers a
/// compensation so a failure rolls back cleanly in reverse order.
/// </summary>
public sealed class SessionOrchestrator
{
    private readonly PortAllocator _ports;
    private readonly ISessionPlatform _platform;
    private readonly IProcessRunner _processes;
    private readonly IRdpClientAdapter _rdp;
    private readonly IStreamingHostAdapter _streaming;
    private readonly ICredentialStore _credentials;
    private readonly IWindowsAccountManager? _accounts;
    private readonly OrchestratorOptions _options;
    private readonly SessionEventJournal _journal;
    private readonly TimeProvider _time;
    private readonly IReadOnlyList<ISessionLifecycleHook> _hooks;
    private readonly Lock _sync = new();
    private readonly Dictionary<string, SessionEntry> _entries = new(StringComparer.Ordinal);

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
        IWindowsAccountManager? accountManager = null)
    {
        _ports = ports;
        _platform = platform;
        _processes = processes;
        _rdp = rdp;
        _streaming = streaming;
        _credentials = credentials;
        _accounts = accountManager;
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

    public async Task<SessionRuntimeInfo> StartAsync(SessionProfile profile, CancellationToken cancellationToken = default)
    {
        var instance = InstanceName.Parse(profile.Name);
        if (!_platform.IsSupportedOnCurrentOs)
        {
            throw new PlatformNotSupportedException("WinDuo sessions can only be started on Windows 11.");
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

        var compensations = new Stack<(string Step, Func<Task> Undo)>();
        string step = "allocate network";
        try
        {
            _journal.Record(instance.Value, SessionEventLevel.Info, "Starting session.");

            var network = _ports.Allocate(instance);
            compensations.Push(("release network", () => { _ports.Release(instance); return Task.CompletedTask; }));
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
            compensations.Push(("stop RDP client", () => _processes.StopAsync(rdpProcess.ProcessId, _options.ProcessStopTimeout, CancellationToken.None)));
            entry.RdpClientProcessId = rdpProcess.ProcessId;

            step = "wait for Windows session";
            var handle = await _platform.EnsureSessionAsync(new SessionLaunchRequest(instance, profile, network), cancellationToken);
            if (_options.LogoffOnStop)
            {
                compensations.Push(("log off session", () => _platform.LogoffSessionAsync(handle.WindowsSessionId, CancellationToken.None)));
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
            compensations.Push(("stop streaming host", () => _processes.StopAsync(streamingProcess.ProcessId, _options.ProcessStopTimeout, CancellationToken.None)));
            entry.StreamingHostProcessId = streamingProcess.ProcessId;

            foreach (var hook in _hooks)
            {
                step = $"hook {hook.Name}";
                var context = new SessionHookContext(instance, profile, handle.WindowsSessionId, network);
                await hook.OnSessionStartedAsync(context, cancellationToken);
                compensations.Push(($"undo hook {hook.Name}", () => hook.OnSessionStoppingAsync(context, CancellationToken.None)));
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

    public async Task StopAsync(InstanceName instance, CancellationToken cancellationToken = default)
    {
        SessionEntry? entry;
        Stack<(string Step, Func<Task> Undo)> compensations;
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
            entry.Compensations = new();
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

    /// <summary>Full stop + start using the last known profile. Used by the CLI and the recovery engine.</summary>
    public async Task<SessionRuntimeInfo> RestartAsync(InstanceName instance, CancellationToken cancellationToken = default)
    {
        var profile = GetProfile(instance) ?? throw new KeyNotFoundException($"Unknown instance '{instance}'.");
        await StopAsync(instance, cancellationToken);
        return await StartAsync(profile, cancellationToken);
    }

    /// <summary>Stops only the streaming host process (frees the encoder/GPU) while keeping the Windows session alive.</summary>
    public async Task SuspendStreamingAsync(InstanceName instance, string reason, CancellationToken cancellationToken = default)
    {
        int? pid;
        lock (_sync)
        {
            if (!_entries.TryGetValue(instance.Value, out var entry))
            {
                throw new KeyNotFoundException($"Unknown instance '{instance}'.");
            }

            pid = entry.StreamingHostProcessId;
        }

        if (pid is int p)
        {
            await _processes.StopAsync(p, _options.ProcessStopTimeout, cancellationToken);
            lock (_sync)
            {
                if (_entries.TryGetValue(instance.Value, out var entry) && entry.StreamingHostProcessId == p)
                {
                    entry.StreamingHostProcessId = null;
                }
            }

            _journal.Record(instance.Value, SessionEventLevel.Warning, $"Streaming host stopped: {reason}");
        }
    }

    /// <summary>
    /// Restarts only the streaming host process inside an already-running Windows session without
    /// logging off the user session. Used by the GPU watchdog when Sunshine crashes or stalls.
    /// </summary>
    public async Task<SessionRuntimeInfo> RestartStreamingHostAsync(
        InstanceName instance,
        string reason,
        CancellationToken cancellationToken = default)
    {
        SessionEntry entry;
        int? oldPid;
        int sessionId;
        NetworkAllocation network;
        SessionProfile profile;

        lock (_sync)
        {
            if (!_entries.TryGetValue(instance.Value, out entry!))
            {
                throw new KeyNotFoundException($"Unknown instance '{instance}'.");
            }

            if (entry.WindowsSessionId is not int sid || entry.Network is null)
            {
                throw new InvalidOperationException($"Cannot restart streaming host for '{instance}': Windows session or network allocation is missing.");
            }

            oldPid = entry.StreamingHostProcessId;
            sessionId = sid;
            network = entry.Network;
            profile = entry.Profile;
            entry.State = SessionState.Recovering;
        }

        if (oldPid is int pid)
        {
            await _processes.StopAsync(pid, _options.ProcessStopTimeout, cancellationToken);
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
            entry.StreamingHostProcessId = streamingProcess.ProcessId;
            entry.State = SessionState.Running;
            entry.LastError = null;
            entry.Compensations.Push(("stop streaming host", () => _processes.StopAsync(streamingProcess.ProcessId, _options.ProcessStopTimeout, CancellationToken.None)));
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

    private async Task RunCompensationsAsync(InstanceName instance, Stack<(string Step, Func<Task> Undo)> compensations)
    {
        while (compensations.TryPop(out var c))
        {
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

    private sealed class SessionEntry(InstanceName instance, SessionProfile profile)
    {
        public InstanceName Instance { get; } = instance;
        public SessionProfile Profile { get; } = profile;
        public SessionState State { get; set; }
        public NetworkAllocation? Network { get; set; }
        public int? WindowsSessionId { get; set; }
        public int? RdpClientProcessId { get; set; }
        public int? StreamingHostProcessId { get; set; }
        public DesktopAccessState DesktopAccess { get; set; } = DesktopAccessState.Disconnected;
        public SessionIntegrityLevel AgentIntegrity { get; set; }
        public int? ActiveDpi { get; set; }
        public bool ClientConnected { get; set; }
        public DateTimeOffset? StartedAtUtc { get; set; }
        public DateTimeOffset? LastClientDisconnectUtc { get; set; }
        public string? LastError { get; set; }
        public Stack<(string Step, Func<Task> Undo)> Compensations { get; set; } = new();

        public void ResetRuntime()
        {
            Network = null;
            WindowsSessionId = null;
            RdpClientProcessId = null;
            StreamingHostProcessId = null;
            DesktopAccess = DesktopAccessState.Disconnected;
            ClientConnected = false;
            StartedAtUtc = null;
            Compensations = new();
        }

        public SessionRuntimeInfo Snapshot() => new(
            Instance.Value, State, WindowsSessionId, Network, RdpClientProcessId, StreamingHostProcessId,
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
