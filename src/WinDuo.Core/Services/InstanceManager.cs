using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;

namespace WinDuo.Core.Services;

public sealed record InstanceSummary(
    string InstanceName,
    SessionProfile Profile,
    SessionRuntimeInfo? Runtime);

/// <summary>
/// High-level facade used by <c>WinDuo.Service</c> and <c>WinDuo.Cli</c> to manage configured
/// <c>winduo-*</c> profiles and their live session lifecycles.
/// </summary>
public sealed class InstanceManager(
    IConfigurationStore configStore,
    SessionOrchestrator orchestrator,
    SessionEventJournal journal)
{
    public async Task<IReadOnlyList<InstanceSummary>> ListInstancesAsync(CancellationToken cancellationToken = default)
    {
        var config = await configStore.LoadAsync(cancellationToken);
        var runtimeByName = orchestrator.ListSessions()
            .ToDictionary(s => s.InstanceName, StringComparer.OrdinalIgnoreCase);

        var result = new List<InstanceSummary>(config.Profiles.Count);
        foreach (var profile in config.Profiles)
        {
            runtimeByName.TryGetValue(profile.Name, out var runtime);
            result.Add(new InstanceSummary(profile.Name, profile, runtime));
        }

        return result;
    }

    public async Task<InstanceSummary?> GetInstanceAsync(InstanceName instance, CancellationToken cancellationToken = default)
    {
        var config = await configStore.LoadAsync(cancellationToken);
        var profile = config.Profiles.FirstOrDefault(p => string.Equals(p.Name, instance.Value, StringComparison.OrdinalIgnoreCase));
        if (profile is null)
        {
            return null;
        }

        return new InstanceSummary(profile.Name, profile, orchestrator.GetSession(instance));
    }

    public async Task<SessionProfile> AddProfileAsync(SessionProfile profile, CancellationToken cancellationToken = default)
    {
        var parsed = InstanceName.Parse(profile.Name);
        var normalized = profile with { Name = parsed.Value };

        var config = await configStore.LoadAsync(cancellationToken);
        if (config.Profiles.Any(p => string.Equals(p.Name, parsed.Value, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"Profile '{parsed.Value}' already exists.");
        }

        var updatedProfiles = config.Profiles.Concat([normalized]).ToList();
        await configStore.SaveAsync(config with { Profiles = updatedProfiles }, cancellationToken);
        journal.Record(parsed.Value, SessionEventLevel.Info, "Profile added to configuration.");
        return normalized;
    }

    public async Task<bool> RemoveProfileAsync(InstanceName instance, CancellationToken cancellationToken = default)
    {
        var runtime = orchestrator.GetSession(instance);
        if (runtime is not null && runtime.State is not (SessionState.Stopped or SessionState.Faulted))
        {
            throw new InvalidOperationException($"Cannot remove profile '{instance}' while session is {runtime.State}. Stop it first.");
        }

        var config = await configStore.LoadAsync(cancellationToken);
        var remaining = config.Profiles
            .Where(p => !string.Equals(p.Name, instance.Value, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (remaining.Count == config.Profiles.Count)
        {
            return false;
        }

        await configStore.SaveAsync(config with { Profiles = remaining }, cancellationToken);
        journal.Record(instance.Value, SessionEventLevel.Info, "Profile removed from configuration.");
        return true;
    }

    public async Task<SessionRuntimeInfo> StartInstanceAsync(InstanceName instance, CancellationToken cancellationToken = default)
    {
        var config = await configStore.LoadAsync(cancellationToken);
        var profile = config.Profiles.FirstOrDefault(p => string.Equals(p.Name, instance.Value, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"No configured profile found for '{instance}'.");

        return await orchestrator.StartAsync(profile, cancellationToken);
    }

    public Task StopInstanceAsync(InstanceName instance, CancellationToken cancellationToken = default) =>
        orchestrator.StopAsync(instance, cancellationToken);

    public async Task<SessionRuntimeInfo> RecoverInstanceAsync(InstanceName instance, CancellationToken cancellationToken = default)
    {
        var config = await configStore.LoadAsync(cancellationToken);
        var profile = config.Profiles.FirstOrDefault(p => string.Equals(p.Name, instance.Value, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"No configured profile found for '{instance}'.");

        return await orchestrator.ExecuteExclusiveAsync(instance, async (scope, ct) =>
        {
            var current = scope.CurrentSession;
            if (current is not null && current.State is not SessionState.Stopped)
            {
                journal.Record(instance.Value, SessionEventLevel.Warning, $"Recovering instance from state {current.State}.");
                return await scope.RestartAsync(ct);
            }

            return await scope.StartAsync(profile, ct);
        }, cancellationToken);
    }

    public async Task StopAllActiveAsync(CancellationToken cancellationToken = default)
    {
        foreach (var session in orchestrator.ListSessions())
        {
            if (session.State is not SessionState.Stopped)
            {
                await orchestrator.StopAsync(InstanceName.Parse(session.InstanceName), cancellationToken);
            }
        }
    }

    public IReadOnlyList<SessionEvent> GetLogs(string? instanceName = null, int? last = null) =>
        journal.Snapshot(instanceName, last);
}
