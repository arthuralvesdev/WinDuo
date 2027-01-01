using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;

namespace WinDuo.Core.Services;

/// <summary>
/// Deterministic, path-traversal-safe builder for a <c>winduo-*</c> isolated profile directory tree.
/// </summary>
public static class ProfileLayoutBuilder
{
    public static IsolatedProfileLayout Build(InstanceName instance, SessionProfile profile, string baseDataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDataDirectory);

        string root = string.IsNullOrWhiteSpace(profile.ProfileRootDirectory)
            ? Path.Combine(Path.GetFullPath(baseDataDirectory), "instances", instance.Value)
            : Path.GetFullPath(profile.ProfileRootDirectory);

        return new IsolatedProfileLayout(
            InstanceName: instance.Value,
            RootDirectory: root,
            SunshineDirectory: Path.Combine(root, "sunshine"),
            SteamDataDirectory: Path.Combine(root, "steam"),
            AppDataDirectory: Path.Combine(root, "appdata"),
            TempDirectory: Path.Combine(root, "temp"),
            LogsDirectory: Path.Combine(root, "logs"));
    }
}

/// <summary>
/// Resolves the per-session audio isolation strategy (#6).
/// Defaults to native per-session RDP audio isolation (<c>/audio-mode:redirect</c>), and selects
/// explicit WASAPI sink routing only when a specific <see cref="AudioRoutingPlan.OutputDeviceId"/>
/// is configured.
/// </summary>
public static class AudioRoutingPolicy
{
    public static AudioRoutingMode ResolveMode(AudioRoutingPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return string.IsNullOrWhiteSpace(plan.OutputDeviceId)
            ? AudioRoutingMode.RdpNativeRedirect
            : AudioRoutingMode.ExplicitWasapiSink;
    }
}

/// <summary>
/// Session lifecycle hook that establishes and tears down isolated per-session audio routing.
/// </summary>
public sealed class AudioSessionHook(IAudioSessionRouter router, SessionEventJournal journal) : ISessionLifecycleHook
{
    private readonly Lock _sync = new();
    private readonly Dictionary<string, AudioRoutingHandle> _handles = new(StringComparer.Ordinal);

    public string Name => "audio-isolation";

    public async Task OnSessionStartedAsync(SessionHookContext context, CancellationToken cancellationToken)
    {
        var plan = new AudioRoutingPlan(
            InstanceName: context.Instance.Value,
            WindowsSessionId: context.WindowsSessionId,
            IsolatedVirtualSink: context.Profile.Audio.IsolatedVirtualSink,
            OutputDeviceId: context.Profile.Audio.OutputDeviceId,
            MicrophoneDeviceId: context.Profile.Audio.MicrophoneDeviceId,
            SessionEndpointTag: $"winduo-audio-{context.Instance.Value}-s{context.WindowsSessionId}");

        var handle = await router.EstablishAsync(plan, cancellationToken);
        if (handle.Status == AudioRoutingStatus.NotImplemented)
        {
            journal.Record(
                context.Instance.Value,
                SessionEventLevel.Warning,
                $"Per-session explicit WASAPI audio routing is not implemented on this platform ({handle.Note ?? plan.SessionEndpointTag}).");
            return;
        }

        lock (_sync)
        {
            _handles[context.Instance.Value] = handle;
        }

        if (handle.Status == AudioRoutingStatus.RdpNativeRedirect)
        {
            journal.Record(
                context.Instance.Value,
                SessionEventLevel.Info,
                $"Audio isolation active via native RDP session redirect (/audio-mode:redirect) ({plan.SessionEndpointTag}).");
            return;
        }

        journal.Record(context.Instance.Value, SessionEventLevel.Info, $"Audio routing established ({plan.SessionEndpointTag}).");
    }

    public async Task OnSessionStoppingAsync(SessionHookContext context, CancellationToken cancellationToken)
    {
        AudioRoutingHandle? handle;
        lock (_sync)
        {
            _handles.Remove(context.Instance.Value, out handle);
        }

        if (handle is not null)
        {
            await router.TeardownAsync(handle, cancellationToken);
            journal.Record(context.Instance.Value, SessionEventLevel.Info, $"Audio routing released ({handle.Plan.SessionEndpointTag}).");
        }
    }
}

/// <summary>
/// Session lifecycle hook that prepares and enforces per-instance profile isolation directories.
/// </summary>
public sealed class ProfileIsolationHook(
    IProfileIsolationManager profileManager,
    string baseDataDirectory,
    SessionEventJournal journal) : ISessionLifecycleHook
{
    private readonly Lock _sync = new();
    private readonly Dictionary<string, IsolatedProfileLayout> _layouts = new(StringComparer.Ordinal);

    public string Name => "profile-isolation";

    public async Task OnSessionStartedAsync(SessionHookContext context, CancellationToken cancellationToken)
    {
        var layout = await profileManager.EnsureIsolatedProfileAsync(
            context.Instance,
            context.Profile,
            baseDataDirectory,
            cancellationToken);

        lock (_sync)
        {
            _layouts[context.Instance.Value] = layout;
        }

        journal.Record(context.Instance.Value, SessionEventLevel.Info, $"Isolated profile ready at '{layout.RootDirectory}'.");
    }

    public async Task OnSessionStoppingAsync(SessionHookContext context, CancellationToken cancellationToken)
    {
        IsolatedProfileLayout? layout;
        lock (_sync)
        {
            _layouts.Remove(context.Instance.Value, out layout);
        }

        if (layout is not null)
        {
            await profileManager.ReleaseIsolatedProfileAsync(layout, cancellationToken);
            journal.Record(context.Instance.Value, SessionEventLevel.Info, $"Isolated profile released for '{layout.InstanceName}'.");
        }
    }
}
