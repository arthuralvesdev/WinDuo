namespace WinDuo.Core.Domain;

public enum SessionState
{
    Stopped = 0,
    Starting = 1,
    Running = 2,
    Degraded = 3,
    Recovering = 4,
    Stopping = 5,
    Faulted = 6
}

public enum ColorMode
{
    Sdr = 0,
    HdrExperimental = 1
}

public enum SessionIntegrityLevel
{
    Unknown = 0,
    MediumUser = 1,
    HighElevated = 2,
    SystemService = 3
}

public enum DesktopAccessState
{
    Accessible = 0,
    Locked = 1,
    SecureDesktopUac = 2,
    Disconnected = 3,
    AccessDenied = 4
}

public sealed record DisplayProfile(
    int Width = 1920,
    int Height = 1080,
    int RefreshRateHz = 60,
    int DpiScalePercent = 100,
    ColorMode ColorMode = ColorMode.Sdr)
{
    public static DisplayProfile PoCBaseline { get; } = new(1920, 1080, 60, 100, ColorMode.Sdr);
}

public sealed record NetworkAllocation(
    string LoopbackAddress,
    int RdpPort,
    int SunshineBasePort,
    int SunshineHttpsPort,
    int SunshineWebUiPort,
    int SunshineRtspPort,
    int SunshineVideoPort,
    int SunshineAudioPort,
    int SunshineControlPort);

public sealed record AudioProfile(
    bool IsolatedVirtualSink = true,
    string? OutputDeviceId = null,
    string? MicrophoneDeviceId = null);

public sealed record CpuAffinitySpec(
    bool Enabled = false,
    long ProcessorMask = 0);

public sealed record GpuSelection(
    string? PreferredAdapterLuid = null,
    string? PreferredAdapterName = null,
    bool RequireDedicatedHardwareEncoder = true);

public sealed record SessionProfile(
    string Name,
    string WindowsAccountName,
    DisplayProfile Display,
    AudioProfile Audio,
    GpuSelection Gpu,
    CpuAffinitySpec CpuAffinity,
    bool EnableControllerIsolation = true,
    string VirtualControllerProfile = "x360",
    bool EnforceSdrBaseline = true,
    bool NormalizeDpiOnStart = true,
    bool AllowIsolatedSteam = true,
    string? ProfileRootDirectory = null,
    string? StreamingBindAddress = null);

public sealed record SessionRuntimeInfo(
    string InstanceName,
    SessionState State,
    int? WindowsSessionId,
    NetworkAllocation? Network,
    int? RdpClientProcessId,
    int? StreamingHostProcessId,
    DesktopAccessState DesktopAccess,
    SessionIntegrityLevel AgentIntegrity,
    int? ActiveDpiScalePercent,
    bool ClientConnected,
    DateTimeOffset? StartedAtUtc,
    DateTimeOffset? LastClientDisconnectUtc,
    string? LastError);

public sealed record WinDuoConfiguration(
    int SchemaVersion,
    string DataDirectory,
    string LogsDirectory,
    string DependenciesDirectory,
    int BaseSunshinePort,
    int PortBlockStride,
    int RdpPort,
    TimeSpan WatchdogPollInterval,
    TimeSpan IdleGpuReleaseTimeout,
    int MaxConsecutiveRecoveries,
    IReadOnlyList<SessionProfile> Profiles)
{
    public static WinDuoConfiguration CreateDefault(string? rootDir = null)
    {
        string root = string.IsNullOrWhiteSpace(rootDir) ? ".winduo" : rootDir;
        return new WinDuoConfiguration(
            SchemaVersion: 1,
            DataDirectory: Path.Combine(root, "data"),
            LogsDirectory: Path.Combine(root, "logs"),
            DependenciesDirectory: Path.Combine(root, "deps"),
            BaseSunshinePort: Services.PortAllocator.DefaultBasePort,
            PortBlockStride: 100,
            RdpPort: 3389,
            WatchdogPollInterval: TimeSpan.FromSeconds(5),
            IdleGpuReleaseTimeout: TimeSpan.FromSeconds(30),
            MaxConsecutiveRecoveries: 3,
            Profiles:
            [
                new SessionProfile(
                    Name: "winduo-seat1",
                    WindowsAccountName: "winduo-seat1",
                    Display: DisplayProfile.PoCBaseline,
                    Audio: new AudioProfile(),
                    Gpu: new GpuSelection(),
                    CpuAffinity: new CpuAffinitySpec())
            ]);
    }
}
