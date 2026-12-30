using WinDuo.Core.Domain;

namespace WinDuo.Core.Abstractions;

public enum AudioRoutingStatus
{
    Active = 0,
    NotImplemented = 1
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
    string? Note = null);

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
