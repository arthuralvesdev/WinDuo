using WinDuo.Core.Services;
using Xunit;

namespace WinDuo.Diagnostics.Tests;

public sealed class HostProbeInterpreterTests
{
    [Fact]
    public void InterpretGpus_NullReturnsNull_PreservingDoctorUnknown()
    {
        Assert.Null(HostProbeInterpreter.InterpretGpus(null));
    }

    [Fact]
    public void InterpretGpus_MapsVendorsPcieVramAndFiltersSoftwareAdapterWhenHardwarePresent()
    {
        var raw = new List<RawGpuAdapterSnapshot>
        {
            new(0x10DE, 0x2786, 0, 0x00012345, "NVIDIA GeForce RTX 4070 ", 12UL * 1024 * 1024 * 1024, false, 1, 0, 0),
            new(0x8086, 0xA780, 0, 0x00023456, "Intel(R) UHD Graphics 770", 128UL * 1024 * 1024, false, 0, 2, 0),
            new(0x1414, 0x008C, 0, 0x00034567, "Microsoft Basic Render Driver", 0, true, 0, 0, 0)
        };

        var gpus = HostProbeInterpreter.InterpretGpus(raw);

        Assert.NotNull(gpus);
        Assert.Equal(2, gpus.Count);

        var nvidia = gpus[0];
        Assert.Equal("NVIDIA", nvidia.Vendor);
        Assert.Equal("NVIDIA GeForce RTX 4070", nvidia.Name);
        Assert.Equal("0x00000000-0x00012345", nvidia.Luid);
        Assert.Equal(12288, nvidia.DedicatedVideoMemoryMb);
        Assert.Equal(1, nvidia.PciBus);
        Assert.Equal(0, nvidia.PciDevice);
        Assert.Equal(0, nvidia.PciFunction);
        Assert.True(nvidia.SupportsHardwareEncoding);
        Assert.False(nvidia.IsIntegrated);

        var intel = gpus[1];
        Assert.Equal("Intel", intel.Vendor);
        Assert.True(intel.SupportsHardwareEncoding);
        Assert.True(intel.IsIntegrated);
    }

    [Fact]
    public void InterpretGpus_OnlySoftwareAdapter_RetainsAdapterWithoutHardwareEncoding()
    {
        var raw = new List<RawGpuAdapterSnapshot>
        {
            new(0x1414, 0x008C, 0, 0x1, "Microsoft Basic Render Driver", 0, true)
        };

        var gpus = HostProbeInterpreter.InterpretGpus(raw);

        Assert.NotNull(gpus);
        var gpu = Assert.Single(gpus);
        Assert.Equal("Microsoft", gpu.Vendor);
        Assert.False(gpu.SupportsHardwareEncoding);
        Assert.True(gpu.IsIntegrated);
    }

    [Fact]
    public void InterpretGpus_ClassifiesAmdApuVsDiscreteAndIntelArcDiscrete()
    {
        var raw = new List<RawGpuAdapterSnapshot>
        {
            new(0x1002, 0x164E, 0, 1, "AMD Radeon(TM) Graphics", 512UL * 1024 * 1024, false, 0x10, 0, 0),
            new(0x1002, 0x744C, 0, 2, "AMD Radeon RX 7900 XTX", 24UL * 1024 * 1024 * 1024, false, 3, 0, 0),
            new(0x8086, 0x56A0, 0, 3, "Intel(R) Arc(TM) A770 Graphics", 16UL * 1024 * 1024 * 1024, false, 4, 0, 0)
        };

        var gpus = HostProbeInterpreter.InterpretGpus(raw);
        Assert.NotNull(gpus);
        Assert.True(gpus[0].IsIntegrated);
        Assert.False(gpus[1].IsIntegrated);
        Assert.False(gpus[2].IsIntegrated);
        Assert.All(gpus, g => Assert.True(g.SupportsHardwareEncoding));
    }

    [Fact]
    public void InterpretDisplays_NullReturnsNull_PreservingDoctorUnknown()
    {
        Assert.Null(HostProbeInterpreter.InterpretDisplays(null));
    }

    [Fact]
    public void InterpretDisplays_ComputesRefreshRateRelativeDpiHdrAndVirtualFlag()
    {
        var raw = new List<RawDisplayTargetSnapshot>
        {
            // Recommended = 150% (minRel = -2), current = recommended (curRel = 0) -> 150%
            new(@"\\.\DISPLAY1", "LG UltraGear", 3840, 2160, 143998, 1000, -2, 0, 4, HdrEnabled: true, OutputTechnology: 10),
            // Recommended = 100% (minRel = 0), current = +1 step -> 125%; IndirectVirtual = 17
            new(@"\\.\DISPLAY2", "WinDuo Virtual Display", 1920, 1080, 59940, 1000, 0, 1, 3, HdrEnabled: false, OutputTechnology: 17),
            // Zero-dimension inactive target should be skipped
            new(@"\\.\DISPLAY3", "Ghost", 0, 0, 0, 0, null, null, null, false, 0)
        };

        var displays = HostProbeInterpreter.InterpretDisplays(raw);

        Assert.NotNull(displays);
        Assert.Equal(2, displays.Count);

        Assert.Equal(@"\\.\DISPLAY1", displays[0].DeviceName);
        Assert.Equal(3840, displays[0].Width);
        Assert.Equal(2160, displays[0].Height);
        Assert.Equal(144, displays[0].RefreshRateHz);
        Assert.Equal(150, displays[0].DpiScalePercent);
        Assert.False(displays[0].IsVirtualDisplay);
        Assert.True(displays[0].HdrEnabled);

        Assert.Equal(60, displays[1].RefreshRateHz);
        Assert.Equal(125, displays[1].DpiScalePercent);
        Assert.True(displays[1].IsVirtualDisplay);
        Assert.False(displays[1].HdrEnabled);
    }

    [Theory]
    [InlineData(0, 0, 4, 100)]
    [InlineData(-2, -2, 4, 100)]
    [InlineData(-2, 0, 4, 150)]
    [InlineData(-2, 2, 4, 200)]
    [InlineData(-1, 3, 3, 200)]
    public void ComputeDisplayConfigDpiPercent_MapsRelativeStepsAccurately(int minRel, int curRel, int maxRel, int expected)
    {
        Assert.Equal(expected, HostProbeInterpreter.ComputeDisplayConfigDpiPercent(minRel, curRel, maxRel));
    }

    [Fact]
    public void InterpretAudioEndpoints_HandlesNullBlankIdsAndMissingFriendlyNames()
    {
        Assert.Null(HostProbeInterpreter.InterpretAudioEndpoints(null));

        var raw = new List<RawAudioEndpointSnapshot>
        {
            new("{0.0.0.00000000}.{abc}", " Speakers (Realtek) ", IsCapture: false, IsDefault: true),
            new("{0.0.1.00000000}.{def}", null, IsCapture: true, IsDefault: true),
            new("   ", "Ignored", IsCapture: false, IsDefault: false)
        };

        var endpoints = HostProbeInterpreter.InterpretAudioEndpoints(raw);
        Assert.NotNull(endpoints);
        Assert.Equal(2, endpoints.Count);
        Assert.Equal("Speakers (Realtek)", endpoints[0].FriendlyName);
        Assert.False(endpoints[0].IsCapture);
        Assert.True(endpoints[0].IsDefault);
        Assert.Equal("{0.0.1.00000000}.{def}", endpoints[1].FriendlyName);
        Assert.True(endpoints[1].IsCapture);
    }

    [Fact]
    public void EvaluateTermWrapOffsetMatched_LatestEventWinsAndEmptyReturnsNull()
    {
        Assert.Null(HostProbeInterpreter.EvaluateTermWrapOffsetMatched(null));
        Assert.Null(HostProbeInterpreter.EvaluateTermWrapOffsetMatched([]));

        var t0 = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        var eventsAfterUpdateFailure = new List<TermWrapEventRecord>
        {
            new(t0, "TermWrap", 100, "TermWrap offset found and successfully patched termsrv.dll"),
            new(t0.AddHours(2), "TermWrap", 200, "Failed to find offset for termsrv.dll build 26100.9999 (unsupported version)"),
            new(t0.AddHours(3), "OtherProvider", 1, "Unrelated log message")
        };

        Assert.False(HostProbeInterpreter.EvaluateTermWrapOffsetMatched(eventsAfterUpdateFailure));

        var eventsAfterFix = new List<TermWrapEventRecord>(eventsAfterUpdateFailure)
        {
            new(t0.AddHours(4), "TermWrap", 100, "TermWrap offsets matched and hook installed")
        };

        Assert.True(HostProbeInterpreter.EvaluateTermWrapOffsetMatched(eventsAfterFix));
    }

    [Fact]
    public void TryParseEventXml_ExtractsProviderTimestampAndMessageData()
    {
        const string xml = """
            <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
              <System>
                <Provider Name="TermWrap" />
                <EventID>100</EventID>
                <TimeCreated SystemTime="2026-12-30T12:34:56.0000000Z" />
              </System>
              <EventData>
                <Data>TermWrap offset found for termsrv.dll 10.0.26100.2033</Data>
              </EventData>
            </Event>
            """;

        var parsed = HostProbeInterpreter.TryParseEventXml(xml);
        Assert.NotNull(parsed);
        Assert.Equal("TermWrap", parsed.ProviderName);
        Assert.Equal(100, parsed.EventId);
        Assert.Equal(new DateTimeOffset(2026, 12, 30, 12, 34, 56, TimeSpan.Zero), parsed.TimestampUtc);
        Assert.True(HostProbeInterpreter.EvaluateTermWrapOffsetMatched([parsed]));
    }
}
