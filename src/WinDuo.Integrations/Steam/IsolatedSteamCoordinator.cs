using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;
using WinDuo.Core.Services;

namespace WinDuo.Integrations.Steam;

public sealed record RunningSteamInstance(
    IsolatedSteamPlan Plan,
    ManagedProcessHandle Process);

/// <summary>
/// Launches and independently stops isolated Steam instances across separate <c>winduo-*</c>
/// Windows sessions (#8), ensuring closing one instance never affects another seat's Steam process.
/// </summary>
public sealed class IsolatedSteamCoordinator(
    IProcessRunner processRunner,
    SessionEventJournal journal,
    TimeSpan? stopTimeout = null)
{
    private readonly TimeSpan _stopTimeout = stopTimeout ?? TimeSpan.FromSeconds(10);
    private readonly Lock _sync = new();
    private readonly Dictionary<string, RunningSteamInstance> _running = new(StringComparer.OrdinalIgnoreCase);

    public async Task<RunningSteamInstance> LaunchAsync(
        IsolatedSteamPlan plan,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);

        lock (_sync)
        {
            if (_running.ContainsKey(plan.InstanceName))
            {
                throw new InvalidOperationException($"Isolated Steam is already running for '{plan.InstanceName}'.");
            }

            foreach (var existing in _running.Values)
            {
                var validation = IsolatedSteamPlanner.ValidateConcurrentPlans(existing.Plan, plan);
                if (!validation.IsIsolated)
                {
                    throw new InvalidOperationException(
                        $"Cannot launch isolated Steam for '{plan.InstanceName}' alongside '{existing.Plan.InstanceName}': {string.Join(" ", validation.Conflicts)}");
                }
            }
        }

        foreach (string advisory in plan.Advisories)
        {
            journal.Record(plan.InstanceName, SessionEventLevel.Info, advisory);
        }

        var handle = await processRunner.StartAsync(plan.ProcessSpec, cancellationToken);
        var active = new RunningSteamInstance(plan, handle);

        lock (_sync)
        {
            _running[plan.InstanceName] = active;
        }

        journal.Record(
            plan.InstanceName,
            SessionEventLevel.Info,
            $"Launched isolated Steam (PID {handle.ProcessId}) in session {plan.WindowsSessionId} (libraryMode={plan.LibraryMode}).");

        return active;
    }

    public async Task<ProcessStopOutcome> StopInstanceAsync(
        InstanceName instance,
        CancellationToken cancellationToken = default)
    {
        RunningSteamInstance? active;
        lock (_sync)
        {
            if (!_running.Remove(instance.Value, out active))
            {
                return ProcessStopOutcome.AlreadyExited;
            }
        }

        var outcome = await processRunner.StopVerifiedAsync(active.Process, _stopTimeout, cancellationToken);
        journal.Record(
            instance.Value,
            outcome == ProcessStopOutcome.RefusedOwnershipMismatch ? SessionEventLevel.Warning : SessionEventLevel.Info,
            $"Stopped isolated Steam for '{instance.Value}' (PID {active.Process.ProcessId}): {outcome}.");

        return outcome;
    }

    public IReadOnlyList<RunningSteamInstance> ListRunning()
    {
        lock (_sync)
        {
            return _running.Values
                .OrderBy(r => r.Plan.InstanceName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }
}
