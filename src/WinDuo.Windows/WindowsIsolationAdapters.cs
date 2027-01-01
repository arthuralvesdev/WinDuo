using System.Runtime.Versioning;
using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;
using WinDuo.Core.Services;

namespace WinDuo.Windows;

/// <summary>
/// Windows per-session audio isolation adapter ([W]/[V], #6).
/// Uses Windows native per-session RDP audio isolation (SlimFreeRDP <c>/audio-mode:redirect</c>)
/// as the default strategy, and exposes an optional <see cref="IWasapiAudioSinkProvider"/>
/// extension point for explicit WASAPI / virtual-sink device bindings without ever throwing
/// <see cref="NotImplementedException"/>.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsAudioSessionRouter(IWasapiAudioSinkProvider? wasapiSinkProvider = null) : IAudioSessionRouter
{
    public async Task<AudioRoutingHandle> EstablishAsync(AudioRoutingPlan plan, CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        ArgumentNullException.ThrowIfNull(plan);

        var mode = AudioRoutingPolicy.ResolveMode(plan);
        if (mode == AudioRoutingMode.RdpNativeRedirect)
        {
            string id = $"{plan.InstanceName}-s{plan.WindowsSessionId}-rdp-redirect";
            return new AudioRoutingHandle(
                RoutingId: id,
                Plan: plan,
                EstablishedAtUtc: DateTimeOffset.UtcNow,
                Status: AudioRoutingStatus.RdpNativeRedirect,
                Note: "Using native Windows per-session RDP audio isolation via SlimFreeRDP /audio-mode:redirect.",
                Mode: AudioRoutingMode.RdpNativeRedirect);
        }

        if (wasapiSinkProvider is not null)
        {
            return await wasapiSinkProvider.BindSessionSinkAsync(plan, cancellationToken);
        }

        string unimplementedId = $"{plan.InstanceName}-s{plan.WindowsSessionId}-wasapi-unimplemented";
        return new AudioRoutingHandle(
            RoutingId: unimplementedId,
            Plan: plan,
            EstablishedAtUtc: DateTimeOffset.UtcNow,
            Status: AudioRoutingStatus.NotImplemented,
            Note: $"Explicit WASAPI/virtual-sink routing for OutputDeviceId '{plan.OutputDeviceId}' requires an IWasapiAudioSinkProvider; falling back to SlimFreeRDP /audio-mode:redirect.",
            Mode: AudioRoutingMode.ExplicitWasapiSink);
    }

    public async Task TeardownAsync(AudioRoutingHandle handle, CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        ArgumentNullException.ThrowIfNull(handle);

        if (handle.Mode == AudioRoutingMode.ExplicitWasapiSink &&
            handle.Status == AudioRoutingStatus.Active &&
            wasapiSinkProvider is not null)
        {
            await wasapiSinkProvider.ReleaseSessionSinkAsync(handle, cancellationToken);
        }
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
