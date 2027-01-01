using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;

namespace WinDuo.Core.Services;

public sealed record ControllerOwnershipRecord(
    string ControllerId,
    string InstanceName,
    int WindowsSessionId,
    string ProfileName,
    bool Connected,
    DateTimeOffset AttachedAtUtc,
    DateTimeOffset? LastDisconnectedAtUtc = null,
    int ReconnectCount = 0);

public sealed record ControllerAttachResult(
    bool Succeeded,
    ControllerOwnershipRecord? Record,
    string? ConflictReason = null,
    ControllerIsolationAudit? Audit = null);

/// <summary>
/// Routes and tracks virtual and physical controller ownership strictly per <c>winduo-*</c>
/// instance and Windows <c>SessionId</c> (#7, #162).
/// </summary>
public interface IControllerRouter
{
    Task<ControllerAttachResult> AttachForSessionAsync(
        InstanceName instance,
        int windowsSessionId,
        string profileName = "x360",
        CancellationToken cancellationToken = default);

    Task<bool> HandleDisconnectAsync(
        InstanceName instance,
        string controllerId,
        CancellationToken cancellationToken = default);

    Task<ControllerAttachResult> ReconnectForSessionAsync(
        InstanceName instance,
        int windowsSessionId,
        string? profileName = null,
        CancellationToken cancellationToken = default);

    Task DetachAllForSessionAsync(
        InstanceName instance,
        CancellationToken cancellationToken = default);

    bool TryClaimPhysicalController(
        string physicalDeviceId,
        InstanceName instance,
        int windowsSessionId,
        out string? conflictReason);

    bool ReleasePhysicalController(string physicalDeviceId, InstanceName instance);

    IReadOnlyList<ControllerOwnershipRecord> ListOwnedControllers(string? instanceName = null);
}

/// <summary>
/// Domain manager enforcing exclusive controller ownership per instance and Windows <c>SessionId</c>,
/// preventing cross-session leaks (#162) and supporting disconnect/reconnect without restarting the session (#7).
/// </summary>
public sealed class ControllerOwnershipManager(
    IControllerIsolationBackend backend,
    SessionEventJournal journal,
    TimeProvider? timeProvider = null) : IControllerRouter
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly Lock _sync = new();
    private readonly Dictionary<string, ControllerOwnershipRecord> _byControllerId = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, string> _sessionOwners = new();
    private readonly Dictionary<string, (string InstanceName, int SessionId)> _physicalClaims = new(StringComparer.OrdinalIgnoreCase);

    public async Task<ControllerAttachResult> AttachForSessionAsync(
        InstanceName instance,
        int windowsSessionId,
        string profileName = "x360",
        CancellationToken cancellationToken = default)
    {
        if (windowsSessionId <= 0)
        {
            return new ControllerAttachResult(
                Succeeded: false,
                Record: null,
                ConflictReason: $"Session ID {windowsSessionId} is invalid; controllers can only be attached to interactive winduo-* sessions (> 0).");
        }

        string normalizedProfile = NormalizeProfileName(profileName);

        lock (_sync)
        {
            if (_sessionOwners.TryGetValue(windowsSessionId, out string? existingOwner) &&
                !string.Equals(existingOwner, instance.Value, StringComparison.OrdinalIgnoreCase))
            {
                string conflict = $"Session {windowsSessionId} controller ownership is already claimed by '{existingOwner}'; refusing conflict for '{instance.Value}'.";
                journal.Record(instance.Value, SessionEventLevel.Warning, conflict);
                return new ControllerAttachResult(Succeeded: false, Record: null, ConflictReason: conflict);
            }
        }

        var audit = await backend.AuditIsolationAsync(windowsSessionId, cancellationToken);
        LogAuditFindings(instance.Value, windowsSessionId, audit);

        var descriptor = await backend.AttachVirtualControllerAsync(
            instance.Value,
            windowsSessionId,
            normalizedProfile,
            cancellationToken);

        var record = new ControllerOwnershipRecord(
            ControllerId: descriptor.ControllerId,
            InstanceName: instance.Value,
            WindowsSessionId: windowsSessionId,
            ProfileName: normalizedProfile,
            Connected: true,
            AttachedAtUtc: descriptor.CreatedAtUtc == default ? _time.GetUtcNow() : descriptor.CreatedAtUtc);

        lock (_sync)
        {
            _byControllerId[record.ControllerId] = record;
            _sessionOwners[windowsSessionId] = instance.Value;
        }

        journal.Record(
            instance.Value,
            SessionEventLevel.Info,
            $"Attached virtual controller '{record.ControllerId}' (profile={normalizedProfile}) to session {windowsSessionId}.");

        return new ControllerAttachResult(Succeeded: true, Record: record, Audit: audit);
    }

    public async Task<bool> HandleDisconnectAsync(
        InstanceName instance,
        string controllerId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(controllerId);

        ControllerOwnershipRecord? current;
        lock (_sync)
        {
            if (!_byControllerId.TryGetValue(controllerId, out current) ||
                !string.Equals(current.InstanceName, instance.Value, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            _byControllerId[controllerId] = current with
            {
                Connected = false,
                LastDisconnectedAtUtc = _time.GetUtcNow()
            };
        }

        await backend.DetachVirtualControllerAsync(controllerId, cancellationToken);
        journal.Record(
            instance.Value,
            SessionEventLevel.Warning,
            $"Controller '{controllerId}' disconnected from session {current.WindowsSessionId}; session kept alive for seamless reconnect.");
        return true;
    }

    public async Task<ControllerAttachResult> ReconnectForSessionAsync(
        InstanceName instance,
        int windowsSessionId,
        string? profileName = null,
        CancellationToken cancellationToken = default)
    {
        if (windowsSessionId <= 0)
        {
            return new ControllerAttachResult(
                Succeeded: false,
                Record: null,
                ConflictReason: $"Session ID {windowsSessionId} is invalid for controller reconnect.");
        }

        int previousReconnects = 0;
        string effectiveProfile = string.IsNullOrWhiteSpace(profileName) ? "x360" : NormalizeProfileName(profileName);
        var staleIds = new List<string>();

        lock (_sync)
        {
            if (_sessionOwners.TryGetValue(windowsSessionId, out string? existingOwner) &&
                !string.Equals(existingOwner, instance.Value, StringComparison.OrdinalIgnoreCase))
            {
                string conflict = $"Cannot reconnect controller for '{instance.Value}' in session {windowsSessionId}: owned by '{existingOwner}'.";
                journal.Record(instance.Value, SessionEventLevel.Warning, conflict);
                return new ControllerAttachResult(Succeeded: false, Record: null, ConflictReason: conflict);
            }

            foreach (var existing in _byControllerId.Values.Where(r =>
                         string.Equals(r.InstanceName, instance.Value, StringComparison.OrdinalIgnoreCase) &&
                         r.WindowsSessionId == windowsSessionId))
            {
                previousReconnects = Math.Max(previousReconnects, existing.ReconnectCount);
                if (string.IsNullOrWhiteSpace(profileName))
                {
                    effectiveProfile = existing.ProfileName;
                }

                staleIds.Add(existing.ControllerId);
            }
        }

        foreach (string staleId in staleIds)
        {
            await backend.DetachVirtualControllerAsync(staleId, cancellationToken);
            lock (_sync)
            {
                _byControllerId.Remove(staleId);
            }
        }

        var attached = await AttachForSessionAsync(instance, windowsSessionId, effectiveProfile, cancellationToken);
        if (!attached.Succeeded || attached.Record is null)
        {
            return attached;
        }

        var updated = attached.Record with { ReconnectCount = previousReconnects + 1 };
        lock (_sync)
        {
            _byControllerId[updated.ControllerId] = updated;
        }

        journal.Record(
            instance.Value,
            SessionEventLevel.Info,
            $"Reconnected controller '{updated.ControllerId}' in existing session {windowsSessionId} without restarting session (reconnect #{updated.ReconnectCount}).");

        return attached with { Record = updated };
    }

    public async Task DetachAllForSessionAsync(InstanceName instance, CancellationToken cancellationToken = default)
    {
        List<ControllerOwnershipRecord> owned;
        lock (_sync)
        {
            owned = _byControllerId.Values
                .Where(r => string.Equals(r.InstanceName, instance.Value, StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach (var rec in owned)
            {
                _byControllerId.Remove(rec.ControllerId);
                if (_sessionOwners.TryGetValue(rec.WindowsSessionId, out string? owner) &&
                    string.Equals(owner, instance.Value, StringComparison.OrdinalIgnoreCase))
                {
                    _sessionOwners.Remove(rec.WindowsSessionId);
                }
            }

            foreach (var physicalId in _physicalClaims
                         .Where(kv => string.Equals(kv.Value.InstanceName, instance.Value, StringComparison.OrdinalIgnoreCase))
                         .Select(kv => kv.Key)
                         .ToList())
            {
                _physicalClaims.Remove(physicalId);
            }
        }

        foreach (var rec in owned)
        {
            await backend.DetachVirtualControllerAsync(rec.ControllerId, cancellationToken);
        }

        if (owned.Count > 0)
        {
            journal.Record(instance.Value, SessionEventLevel.Info, $"Detached {owned.Count} virtual controller(s) on session stop.");
        }
    }

    public bool TryClaimPhysicalController(
        string physicalDeviceId,
        InstanceName instance,
        int windowsSessionId,
        out string? conflictReason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(physicalDeviceId);
        if (windowsSessionId <= 0)
        {
            conflictReason = $"Session ID {windowsSessionId} is invalid for physical controller claim.";
            return false;
        }

        lock (_sync)
        {
            if (_physicalClaims.TryGetValue(physicalDeviceId, out var existing))
            {
                if (string.Equals(existing.InstanceName, instance.Value, StringComparison.OrdinalIgnoreCase) &&
                    existing.SessionId == windowsSessionId)
                {
                    conflictReason = null;
                    return true;
                }

                conflictReason = $"Physical controller '{physicalDeviceId}' is already claimed by '{existing.InstanceName}' (session {existing.SessionId}).";
                journal.Record(instance.Value, SessionEventLevel.Warning, conflictReason);
                return false;
            }

            _physicalClaims[physicalDeviceId] = (instance.Value, windowsSessionId);
            conflictReason = null;
            return true;
        }
    }

    public bool ReleasePhysicalController(string physicalDeviceId, InstanceName instance)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(physicalDeviceId);
        lock (_sync)
        {
            if (_physicalClaims.TryGetValue(physicalDeviceId, out var existing) &&
                string.Equals(existing.InstanceName, instance.Value, StringComparison.OrdinalIgnoreCase))
            {
                _physicalClaims.Remove(physicalDeviceId);
                return true;
            }

            return false;
        }
    }

    public IReadOnlyList<ControllerOwnershipRecord> ListOwnedControllers(string? instanceName = null)
    {
        lock (_sync)
        {
            IEnumerable<ControllerOwnershipRecord> query = _byControllerId.Values;
            if (!string.IsNullOrWhiteSpace(instanceName))
            {
                query = query.Where(r => string.Equals(r.InstanceName, instanceName, StringComparison.OrdinalIgnoreCase));
            }

            return query.OrderBy(r => r.InstanceName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.ControllerId, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public static string NormalizeProfileName(string? profileName)
    {
        if (string.IsNullOrWhiteSpace(profileName))
        {
            return "x360";
        }

        return profileName.Trim().ToLowerInvariant() switch
        {
            "x360" or "xbox" or "xbox360" or "xinput" => "x360",
            "ds4" or "dualshock4" => "ds4",
            var other => other
        };
    }

    private void LogAuditFindings(string instanceName, int windowsSessionId, ControllerIsolationAudit audit)
    {
        if (!audit.HidMaestroAvailable)
        {
            journal.Record(
                instanceName,
                SessionEventLevel.Warning,
                $"Controller isolation backend unavailable for session {windowsSessionId}; verify HIDMaestro/HidHide to prevent #162 leaks to the main desktop.");
        }

        if (audit.SteamXboxFilterInStack || audit.SteamWhitelistedInHidHide || audit.DeferredNodeRestartDetected)
        {
            journal.Record(
                instanceName,
                SessionEventLevel.Warning,
                $"Controller leak risk (#162) detected in session {windowsSessionId}: SteamXboxFilter={audit.SteamXboxFilterInStack}, SteamWhitelistedInHidHide={audit.SteamWhitelistedInHidHide}, DeferredRestart={audit.DeferredNodeRestartDetected}.");
        }

        foreach (string warning in audit.Warnings)
        {
            journal.Record(instanceName, SessionEventLevel.Warning, warning);
        }
    }
}

/// <summary>
/// Session lifecycle hook that attaches and detaches isolated virtual controllers for each
/// <c>winduo-*</c> session when <see cref="SessionProfile.EnableControllerIsolation"/> is enabled (#7, #162).
/// </summary>
public sealed class ControllerSessionHook(IControllerRouter router, SessionEventJournal journal) : ISessionLifecycleHook
{
    public string Name => "controller-isolation";

    public async Task OnSessionStartedAsync(SessionHookContext context, CancellationToken cancellationToken)
    {
        if (!context.Profile.EnableControllerIsolation)
        {
            return;
        }

        var result = await router.AttachForSessionAsync(
            context.Instance,
            context.WindowsSessionId,
            context.Profile.VirtualControllerProfile,
            cancellationToken);

        if (!result.Succeeded)
        {
            journal.Record(
                context.Instance.Value,
                SessionEventLevel.Warning,
                $"Controller attachment skipped/conflicted: {result.ConflictReason ?? "unknown error"}");
        }
    }

    public Task OnSessionStoppingAsync(SessionHookContext context, CancellationToken cancellationToken) =>
        router.DetachAllForSessionAsync(context.Instance, cancellationToken);
}
