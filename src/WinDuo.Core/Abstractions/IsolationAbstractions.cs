using WinDuo.Core.Domain;

namespace WinDuo.Core.Abstractions;

public enum AudioRoutingStatus
{
    Active = 0,
    NotImplemented = 1,
    RdpNativeRedirect = 2
}

public enum AudioRoutingMode
{
    /// <summary>
    /// Default strategy (#6): relies on Windows per-session RDP audio isolation created by
    /// SlimFreeRDP <c>/audio-mode:redirect</c> so each <c>winduo-*</c> session has its own
    /// remote audio endpoint independent of the primary console desktop.
    /// </summary>
    RdpNativeRedirect = 0,

    /// <summary>
    /// Explicit per-session WASAPI / virtual audio sink binding when a specific
    /// <c>OutputDeviceId</c> is configured and a provider is registered.
    /// </summary>
    ExplicitWasapiSink = 1
}

public sealed record AudioRoutingPlan(
    string InstanceName,
    int WindowsSessionId,
    bool IsolatedVirtualSink,
    string? OutputDeviceId,
    string? MicrophoneDeviceId,
    string SessionEndpointTag);

public sealed record AudioRoutingHandle(
    string RoutingId,
    AudioRoutingPlan Plan,
    DateTimeOffset EstablishedAtUtc,
    AudioRoutingStatus Status = AudioRoutingStatus.Active,
    string? Note = null,
    AudioRoutingMode Mode = AudioRoutingMode.RdpNativeRedirect);

/// <summary>
/// Optional extension point for explicit per-session WASAPI / virtual audio sink routing.
/// When not registered, explicit <c>OutputDeviceId</c> bindings report
/// <see cref="AudioRoutingStatus.NotImplemented"/> rather than throwing or faking success.
/// </summary>
public interface IWasapiAudioSinkProvider
{
    Task<AudioRoutingHandle> BindSessionSinkAsync(AudioRoutingPlan plan, CancellationToken cancellationToken = default);
    Task ReleaseSessionSinkAsync(AudioRoutingHandle handle, CancellationToken cancellationToken = default);
}

/// <summary>
/// Manages per-session audio isolation (output sink assignment and microphone routing) for a
/// <c>winduo-*</c> instance.
/// </summary>
public interface IAudioSessionRouter
{
    Task<AudioRoutingHandle> EstablishAsync(AudioRoutingPlan plan, CancellationToken cancellationToken = default);
    Task TeardownAsync(AudioRoutingHandle handle, CancellationToken cancellationToken = default);
}

public sealed record IsolatedProfileLayout(
    string InstanceName,
    string RootDirectory,
    string SunshineDirectory,
    string SteamDataDirectory,
    string AppDataDirectory,
    string TempDirectory,
    string LogsDirectory);

/// <summary>
/// Prepares and enforces per-instance filesystem and permission isolation for <c>winduo-*</c>
/// user profiles.
/// </summary>
public interface IProfileIsolationManager
{
    Task<IsolatedProfileLayout> EnsureIsolatedProfileAsync(
        InstanceName instance,
        SessionProfile profile,
        string baseDataDirectory,
        CancellationToken cancellationToken = default);

    Task ReleaseIsolatedProfileAsync(
        IsolatedProfileLayout layout,
        CancellationToken cancellationToken = default);
}
