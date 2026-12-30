using System.Runtime.Versioning;
using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;
using WinDuo.Core.Services;

namespace WinDuo.Windows;

/// <summary>
/// Windows per-session audio isolation adapter ([W]/[V]).
/// CoreAudio / virtual audio sink routing is not implemented yet; explicitly reports
/// <see cref="AudioRoutingStatus.NotImplemented"/> rather than pretending audio was isolated.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsAudioSessionRouter : IAudioSessionRouter
{
    public Task<AudioRoutingHandle> EstablishAsync(AudioRoutingPlan plan, CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        string id = $"{plan.InstanceName}-s{plan.WindowsSessionId}-unimplemented";
        return Task.FromResult(new AudioRoutingHandle(
            RoutingId: id,
            Plan: plan,
            EstablishedAtUtc: DateTimeOffset.UtcNow,
            Status: AudioRoutingStatus.NotImplemented,
            Note: "CoreAudio/virtual-sink per-session routing is not yet implemented; audio currently relies on SlimFreeRDP /audio-mode:redirect."));
    }

    public Task TeardownAsync(AudioRoutingHandle handle, CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        _ = handle;
        return Task.CompletedTask;
    }

    private static void EnsureWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("WindowsAudioSessionRouter requires Windows 11.");
        }
    }
}

/// <summary>
/// Windows per-instance filesystem profile isolation manager ([W]/[V]).
/// Creates the isolated directory hierarchy for a <c>winduo-*</c> seat.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsProfileIsolationManager : IProfileIsolationManager
{
    public Task<IsolatedProfileLayout> EnsureIsolatedProfileAsync(
        InstanceName instance,
        SessionProfile profile,
        string baseDataDirectory,
        CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        var layout = ProfileLayoutBuilder.Build(instance, profile, baseDataDirectory);
        Directory.CreateDirectory(layout.RootDirectory);
        Directory.CreateDirectory(layout.SunshineDirectory);
        Directory.CreateDirectory(layout.SteamDataDirectory);
        Directory.CreateDirectory(layout.AppDataDirectory);
        Directory.CreateDirectory(layout.TempDirectory);
        Directory.CreateDirectory(layout.LogsDirectory);
        return Task.FromResult(layout);
    }

    public Task ReleaseIsolatedProfileAsync(IsolatedProfileLayout layout, CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        if (Directory.Exists(layout.TempDirectory))
        {
            foreach (string file in Directory.EnumerateFiles(layout.TempDirectory))
            {
                try
                {
                    File.Delete(file);
                }
                catch (IOException)
                {
                    // File still held by closing process; ignored on teardown.
                }
            }
        }

        return Task.CompletedTask;
    }

    private static void EnsureWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("WindowsProfileIsolationManager requires Windows 11.");
        }
    }
}
