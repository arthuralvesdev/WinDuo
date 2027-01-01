using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;
using WinDuo.Core.Watchdog;
using Xunit;

namespace WinDuo.Watchdog.Tests;

public sealed class GpuTelemetryProbesTests
{
    private static SessionRuntimeInfo SampleSession(string name = "winduo-seat1", int sid = 3, int pid = 4242) => new(
        InstanceName: name,
        State: SessionState.Running,
        WindowsSessionId: sid,
        Network: new NetworkAllocation("127.0.0.2", 48089, 48084, 48090, 48099, 48110, 48098, 48099, 48100),
        RdpClientProcessId: 1001,
        StreamingHostProcessId: pid,
        DesktopAccess: DesktopAccessState.Accessible,
        AgentIntegrity: SessionIntegrityLevel.SystemService,
        ActiveDpiScalePercent: 100,
        ClientConnected: false,
        StartedAtUtc: new DateTimeOffset(2026, 12, 30, 10, 0, 0, TimeSpan.Zero),
        LastClientDisconnectUtc: null,
        LastError: null);

    [Fact]
    public void PdhGpuCounterParser_ExtractsTargetPidUtilizationEncoderAndVramIgnoringOtherPids()
    {
        var engineSamples = new List<PdhCounterSample>
        {
            new("pid_4242_luid_0x00000000_0x00012345_phys_0_eng_0_engtype_3D", 14.5),
            new("pid_4242_luid_0x00000000_0x00012345_phys_0_eng_1_engtype_VideoEncode", 22.3),
            new("pid_9999_luid_0x00000000_0x00099999_phys_0_eng_1_engtype_VideoEncode", 80.0)
        };

        var memorySamples = new List<PdhCounterSample>
        {
            new("pid_4242_luid_0x00000000_0x00012345_phys_0", 512.0 * 1024 * 1024),
            new("pid_9999_luid_0x00000000_0x00099999_phys_0", 4096.0 * 1024 * 1024)
        };

        var snapshot = PdhGpuCounterParser.ParseProcessMetrics(4242, engineSamples, memorySamples);

        Assert.Equal("0x00000000-0x00012345", snapshot.AdapterLuid);
        Assert.Equal(36.8, snapshot.GpuUtilizationPercent);
        Assert.Equal(512, snapshot.AllocatedVramMb);
        Assert.True(snapshot.EncoderSessionActive);
    }

    [Fact]
    public void PdhGpuCounterParser_PreservesNullForUnreadableCountersNeverZero()
    {
        var bothNull = PdhGpuCounterParser.ParseProcessMetrics(4242, null, null);
        Assert.Null(bothNull.GpuUtilizationPercent);
        Assert.Null(bothNull.AllocatedVramMb);
        Assert.Null(bothNull.EncoderSessionActive);
        Assert.Null(bothNull.AdapterLuid);

        var onlyMemory = PdhGpuCounterParser.ParseProcessMetrics(
            4242,
            engineSamples: null,
            memorySamples: [new PdhCounterSample("pid_4242_luid_0x00000000_0x0000ABCD_phys_0", 256.0 * 1024 * 1024)]);

        Assert.Null(onlyMemory.GpuUtilizationPercent);
        Assert.Null(onlyMemory.EncoderSessionActive);
        Assert.Equal(256, onlyMemory.AllocatedVramMb);
        Assert.Equal("0x00000000-0x0000ABCD", onlyMemory.AdapterLuid);

        var onlyEngineIdle = PdhGpuCounterParser.ParseProcessMetrics(
            4242,
            engineSamples: [new PdhCounterSample("pid_4242_luid_0x00000000_0x0000ABCD_phys_0_eng_0_engtype_VideoEncode", 0.0)],
            memorySamples: null);

        Assert.Equal(0.0, onlyEngineIdle.GpuUtilizationPercent);
        Assert.False(onlyEngineIdle.EncoderSessionActive);
        Assert.Null(onlyEngineIdle.AllocatedVramMb);
    }

    [Fact]
    public void SunshineLogTelemetryParser_TracksConnectDisconnectAndResetsOnNewStartup()
    {
        string[] linesAfterStartup =
        [
            "[2026:12:30:10:00:01]: Info: Sunshine version: 2025.122.141614",
            "[2026:12:30:10:00:02]: Info: Configuration UI available at [https://localhost:48090]"
        ];
        var idle = SunshineLogTelemetryParser.ParseClientStatus(linesAfterStartup);
        Assert.False(idle.ClientConnected);
        Assert.Null(idle.CaptureStalledOrBlackFrame);

        string[] linesConnected =
        [
            .. linesAfterStartup,
            "[2026:12:30:10:01:00]: Info: CLIENT CONNECTED"
        ];
        Assert.True(SunshineLogTelemetryParser.ParseClientStatus(linesConnected).ClientConnected);

        string[] linesDisconnected =
        [
            .. linesConnected,
            "[2026:12:30:10:05:00]: Info: CLIENT DISCONNECTED"
        ];
        Assert.False(SunshineLogTelemetryParser.ParseClientStatus(linesDisconnected).ClientConnected);

        // A fresh Sunshine restart after an ungraceful previous run must ignore the stale CLIENT CONNECTED.
        string[] linesRestarted =
        [
            .. linesConnected,
            "[2026:12:30:10:10:00]: Info: Sunshine version: 2025.122.141614"
        ];
        Assert.False(SunshineLogTelemetryParser.ParseClientStatus(linesRestarted).ClientConnected);
    }

    [Fact]
    public void SunshineLogTelemetryParser_UnrecognizedOrEmptyLogReturnsNull()
    {
        Assert.Null(SunshineLogTelemetryParser.ParseClientStatus(null).ClientConnected);
        Assert.Null(SunshineLogTelemetryParser.ParseClientStatus([]).ClientConnected);
        Assert.Null(SunshineLogTelemetryParser.ParseClientStatus(["random line without markers"]).ClientConnected);
    }

    [Fact]
    public async Task SunshineLogFileClientProbe_ReadsInstanceLogAndReturnsNullWhenMissing()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"winduo-telemetry-{Guid.NewGuid():N}");
        try
        {
            var probe = new SunshineLogFileClientProbe(tempRoot);
            var session = SampleSession();

            var missing = await probe.SampleClientAsync(session);
            Assert.Null(missing.ClientConnected);
            Assert.Null(missing.CaptureStalledOrBlackFrame);

            string instanceDir = Path.Combine(tempRoot, session.InstanceName);
            Directory.CreateDirectory(instanceDir);
            string logPath = Path.Combine(instanceDir, "sunshine.log");
            await File.WriteAllTextAsync(logPath, "Info: Sunshine version: 2025.1\nInfo: CLIENT CONNECTED\n");

            var connected = await probe.SampleClientAsync(session);
            Assert.True(connected.ClientConnected);
            Assert.Null(connected.CaptureStalledOrBlackFrame);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void GpuTelemetryAssembler_ComputesAvailablePartialAndUnavailableAccurately()
    {
        var session = SampleSession();
        var now = new DateTimeOffset(2026, 12, 30, 10, 5, 0, TimeSpan.Zero);

        var unavailable = GpuTelemetryAssembler.Assemble(
            session,
            processVerifiedInSession: false,
            gpuSnapshot: new ProcessGpuSnapshot("0x0-0x1", 50, 512, true),
            clientSnapshot: new SunshineClientSnapshot(true, null),
            sampledAtUtc: now,
            processNote: "PID not running.");
        Assert.Equal(TelemetryProbeStatus.Unavailable, unavailable.ProbeStatus);
        Assert.Null(unavailable.GpuUtilizationPercent);
        Assert.Null(unavailable.ClientConnected);

        var available = GpuTelemetryAssembler.Assemble(
            session,
            processVerifiedInSession: true,
            gpuSnapshot: new ProcessGpuSnapshot("0x00000000-0x00012345", 18.0, 420, true, "PDH ok"),
            clientSnapshot: new SunshineClientSnapshot(false, null, "Client disconnected"),
            sampledAtUtc: now,
            processNote: "PID verified.");
        Assert.Equal(TelemetryProbeStatus.Available, available.ProbeStatus);
        Assert.Equal(18.0, available.GpuUtilizationPercent);
        Assert.Equal(420, available.AllocatedVramMb);
        Assert.True(available.EncoderSessionActive);
        Assert.False(available.ClientConnected);
        Assert.Null(available.CaptureStalledOrBlackFrame);

        var partial = GpuTelemetryAssembler.Assemble(
            session,
            processVerifiedInSession: true,
            gpuSnapshot: new ProcessGpuSnapshot("0x00000000-0x00012345", 18.0, null, true, "VRAM unavailable"),
            clientSnapshot: new SunshineClientSnapshot(null, null, "Log missing"),
            sampledAtUtc: now,
            processNote: "PID verified.");
        Assert.Equal(TelemetryProbeStatus.Partial, partial.ProbeStatus);
        Assert.Equal(18.0, partial.GpuUtilizationPercent);
        Assert.Null(partial.AllocatedVramMb);
        Assert.Null(partial.ClientConnected);
    }
}
