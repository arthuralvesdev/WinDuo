using System.Collections.Concurrent;
using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;
using WinDuo.Core.Services;
using WinDuo.Integrations.Steam;
using Xunit;

namespace WinDuo.Integrations.Tests;

/// <summary>
/// Unit tests for #8 (two isolated Steam instances across separate Windows sessions,
/// independent teardown, shared read-only library safety, and informational AntiCheatGuard).
/// </summary>
public sealed class IsolatedSteamTests
{
    private static SessionProfile SeatProfile(string name, bool allowSteam = true) =>
        new(name, name, DisplayProfile.PoCBaseline, new AudioProfile(), new GpuSelection(), new CpuAffinitySpec(),
            AllowIsolatedSteam: allowSteam);

    [Fact]
    public void BuildLaunchPlan_TwoInstances_AreFullyIsolatedAcrossSessionsAndDirectories()
    {
        string baseData = Path.Combine(Path.GetTempPath(), "winduo-steam-test");
        var options = new IsolatedSteamLaunchOptions(
            SteamExecutablePath: @"C:\Program Files (x86)\Steam\steam.exe",
            BaseDataDirectory: baseData,
            LibraryMode: SteamLibraryAccessMode.DedicatedPerInstance);

        var plan1 = IsolatedSteamPlanner.BuildLaunchPlan(InstanceName.Parse("winduo-seat1"), SeatProfile("winduo-seat1"), 2, options);
        var plan2 = IsolatedSteamPlanner.BuildLaunchPlan(InstanceName.Parse("winduo-seat2"), SeatProfile("winduo-seat2"), 3, options);

        var validation = IsolatedSteamPlanner.ValidateConcurrentPlans(plan1, plan2);
        Assert.True(validation.IsIsolated);
        Assert.Empty(validation.Conflicts);

        Assert.Equal(2, plan1.ProcessSpec.TargetWindowsSessionId);
        Assert.Equal(3, plan2.ProcessSpec.TargetWindowsSessionId);
        Assert.NotEqual(plan1.SteamUserDataDirectory, plan2.SteamUserDataDirectory);
        Assert.NotEqual(plan1.SteamConfigDirectory, plan2.SteamConfigDirectory);
        Assert.NotEqual(plan1.EffectiveLibraryDirectory, plan2.EffectiveLibraryDirectory);
        Assert.Equal("winduo-seat1", plan1.ProcessSpec.EnvironmentVariables!["WINDUO_INSTANCE"]);
        Assert.Equal("winduo-seat2", plan2.ProcessSpec.EnvironmentVariables!["WINDUO_INSTANCE"]);
    }

    [Fact]
    public void BuildLaunchPlan_SharedReadOnlyLibrary_AllowsConcurrentSeatsWhileIsolatingWritableData()
    {
        string baseData = Path.Combine(Path.GetTempPath(), "winduo-steam-ro-test");
        string sharedLib = Path.Combine(Path.GetTempPath(), "winduo-shared-steam-library");
        var options = new IsolatedSteamLaunchOptions(
            SteamExecutablePath: @"C:\Program Files (x86)\Steam\steam.exe",
            BaseDataDirectory: baseData,
            LibraryMode: SteamLibraryAccessMode.SharedReadOnly,
            SharedLibraryPath: sharedLib);

        var plan1 = IsolatedSteamPlanner.BuildLaunchPlan(InstanceName.Parse("winduo-seat1"), SeatProfile("winduo-seat1"), 2, options);
        var plan2 = IsolatedSteamPlanner.BuildLaunchPlan(InstanceName.Parse("winduo-seat2"), SeatProfile("winduo-seat2"), 3, options);

        Assert.True(plan1.SharedLibraryReadOnly);
        Assert.True(plan2.SharedLibraryReadOnly);
        Assert.Equal(plan1.EffectiveLibraryDirectory, plan2.EffectiveLibraryDirectory);
        Assert.NotEqual(plan1.SteamUserDataDirectory, plan2.SteamUserDataDirectory);
        Assert.True(IsolatedSteamPlanner.ValidateConcurrentPlans(plan1, plan2).IsIsolated);
    }

    [Fact]
    public void BuildLaunchPlan_WhenAllowIsolatedSteamDisabled_Throws()
    {
        var options = new IsolatedSteamLaunchOptions(@"C:\Steam\steam.exe", Path.GetTempPath());

        Assert.Throws<InvalidOperationException>(() =>
            IsolatedSteamPlanner.BuildLaunchPlan(
                InstanceName.Parse("winduo-seat1"),
                SeatProfile("winduo-seat1", allowSteam: false),
                windowsSessionId: 2,
                options));
    }

    [Fact]
    public void BuildLaunchPlan_PreservesStrictlyInformationalAntiCheatGuard()
    {
        var options = new IsolatedSteamLaunchOptions(@"C:\Steam\steam.exe", Path.GetTempPath());
        var detected = new[]
        {
            new AntiCheatComponentInfo("Vanguard", "vgk", Detected: true, "Kernel anti-cheat requires primary console session.")
        };

        var plan = IsolatedSteamPlanner.BuildLaunchPlan(
            InstanceName.Parse("winduo-seat1"),
            SeatProfile("winduo-seat1"),
            windowsSessionId: 2,
            options,
            detected);

        Assert.Contains(plan.Advisories, a => a.Contains("informational only", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(plan.Advisories, a => a.Contains("Vanguard", StringComparison.Ordinal));
        // Must never emit bypass/disable/injection flags.
        Assert.DoesNotContain(plan.ProcessSpec.Arguments, a =>
            a.Contains("bypass", StringComparison.OrdinalIgnoreCase) ||
            a.Contains("insecure", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Coordinator_LaunchesTwoInstancesAndStopsOneIndependently()
    {
        var runner = new FakeSteamProcessRunner();
        var journal = new SessionEventJournal();
        var coordinator = new IsolatedSteamCoordinator(runner, journal);
        var options = new IsolatedSteamLaunchOptions(@"C:\Steam\steam.exe", Path.Combine(Path.GetTempPath(), "winduo-coord"));

        var plan1 = IsolatedSteamPlanner.BuildLaunchPlan(InstanceName.Parse("winduo-seat1"), SeatProfile("winduo-seat1"), 2, options);
        var plan2 = IsolatedSteamPlanner.BuildLaunchPlan(InstanceName.Parse("winduo-seat2"), SeatProfile("winduo-seat2"), 3, options);

        var run1 = await coordinator.LaunchAsync(plan1);
        var run2 = await coordinator.LaunchAsync(plan2);

        Assert.Equal(2, coordinator.ListRunning().Count);
        Assert.True(await runner.IsRunningAsync(run1.Process.ProcessId));
        Assert.True(await runner.IsRunningAsync(run2.Process.ProcessId));

        // Stop seat1 only -> seat2 continues running untouched.
        var outcome = await coordinator.StopInstanceAsync(InstanceName.Parse("winduo-seat1"));
        Assert.Equal(ProcessStopOutcome.Stopped, outcome);
        Assert.False(await runner.IsRunningAsync(run1.Process.ProcessId));
        Assert.True(await runner.IsRunningAsync(run2.Process.ProcessId));
        Assert.Single(coordinator.ListRunning());
        Assert.Equal("winduo-seat2", coordinator.ListRunning()[0].Plan.InstanceName);
    }

    [Fact]
    public async Task Coordinator_RefusesSecondInstanceWithSameSessionId()
    {
        var runner = new FakeSteamProcessRunner();
        var journal = new SessionEventJournal();
        var coordinator = new IsolatedSteamCoordinator(runner, journal);
        var options = new IsolatedSteamLaunchOptions(@"C:\Steam\steam.exe", Path.Combine(Path.GetTempPath(), "winduo-coord-conflict"));

        var plan1 = IsolatedSteamPlanner.BuildLaunchPlan(InstanceName.Parse("winduo-seat1"), SeatProfile("winduo-seat1"), 2, options);
        var plan2SameSession = IsolatedSteamPlanner.BuildLaunchPlan(InstanceName.Parse("winduo-seat2"), SeatProfile("winduo-seat2"), 2, options);

        await coordinator.LaunchAsync(plan1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.LaunchAsync(plan2SameSession));
    }

    private sealed class FakeSteamProcessRunner : IProcessRunner
    {
        private int _nextPid = 5000;
        private readonly ConcurrentDictionary<int, ManagedProcessHandle> _running = new();

        public Task<ManagedProcessHandle> StartAsync(ManagedProcessSpec spec, CancellationToken cancellationToken = default)
        {
            int pid = Interlocked.Increment(ref _nextPid);
            var handle = new ManagedProcessHandle(pid, spec.ExecutablePath, DateTimeOffset.UtcNow, spec.TargetWindowsSessionId);
            _running[pid] = handle;
            return Task.FromResult(handle);
        }

        public Task<bool> IsRunningAsync(int processId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_running.ContainsKey(processId));

        public Task StopAsync(int processId, TimeSpan gracefulTimeout, CancellationToken cancellationToken = default)
        {
            _running.TryRemove(processId, out _);
            return Task.CompletedTask;
        }

        public Task<ProcessStopOutcome> StopVerifiedAsync(
            ManagedProcessHandle expectedProcess,
            TimeSpan gracefulTimeout,
            CancellationToken cancellationToken = default)
        {
            if (!_running.TryGetValue(expectedProcess.ProcessId, out var actual))
            {
                return Task.FromResult(ProcessStopOutcome.AlreadyExited);
            }

            if (actual.WindowsSessionId != expectedProcess.WindowsSessionId)
            {
                return Task.FromResult(ProcessStopOutcome.RefusedOwnershipMismatch);
            }

            _running.TryRemove(expectedProcess.ProcessId, out _);
            return Task.FromResult(ProcessStopOutcome.Stopped);
        }
    }
}
