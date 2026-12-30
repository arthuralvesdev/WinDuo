using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;
using WinDuo.Core.Services;
using WinDuo.Integrations.SlimFreeRdp;
using WinDuo.Integrations.Sunshine;
using Xunit;

namespace WinDuo.Integrations.Tests;

public sealed class SlimFreeRdpAdapterTests
{
    private static SessionProfile Profile() =>
        new("winduo-seat1", "winduo-seat1", DisplayProfile.PoCBaseline, new AudioProfile(), new GpuSelection(), new CpuAffinitySpec());

    private static NetworkAllocation Net() => new PortAllocator().Allocate(InstanceName.Parse("winduo-seat1"));

    [Fact]
    public void Build_PoCBaseline_ProducesHeadless1080pArgs()
    {
        var spec = new SlimFreeRdpAdapter().BuildHeadlessConnectSpec(Profile(), Net(), @"C:\deps\wfreerdp.exe", new SensitiveString("s3cret"));

        Assert.Contains("/v:127.0.0.2", spec.Arguments);
        Assert.Contains("/u:winduo-seat1", spec.Arguments);
        Assert.Contains("/w:1920", spec.Arguments);
        Assert.Contains("/h:1080", spec.Arguments);
        Assert.Contains("/scale-desktop:100", spec.Arguments);
        Assert.Contains("+disable-output", spec.Arguments);
        Assert.Contains("/from-stdin:force", spec.Arguments);
        Assert.Equal(0, spec.TargetWindowsSessionId);
        Assert.True(spec.RunHidden);
    }

    [Fact]
    public void Build_NeverPutsPasswordOnCommandLine()
    {
        var spec = new SlimFreeRdpAdapter().BuildHeadlessConnectSpec(Profile(), Net(), "wfreerdp.exe", new SensitiveString("s3cret"));
        Assert.DoesNotContain(spec.Arguments, a => a.Contains("s3cret", StringComparison.Ordinal) || a.StartsWith("/p:", StringComparison.Ordinal));
        Assert.StartsWith("s3cret", spec.StandardInput!.Reveal(), StringComparison.Ordinal);
        Assert.DoesNotContain("s3cret", spec.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Build_Rejects127001AndNonLoopback()
    {
        var a = new SlimFreeRdpAdapter();
        Assert.Throws<ArgumentException>(() => a.BuildHeadlessConnectSpec(Profile(), Net() with { LoopbackAddress = "127.0.0.1" }, "x.exe", new SensitiveString("p")));
        Assert.Throws<ArgumentException>(() => a.BuildHeadlessConnectSpec(Profile(), Net() with { LoopbackAddress = "192.168.1.5" }, "x.exe", new SensitiveString("p")));
    }

    [Fact]
    public void Build_WithMicrophone_AddsDeviceSelection()
    {
        var p = Profile() with { Audio = new AudioProfile(MicrophoneDeviceId: "{0.0.1.00000000}.{abc}") };
        var spec = new SlimFreeRdpAdapter().BuildHeadlessConnectSpec(p, Net(), "x.exe", new SensitiveString("p"));
        Assert.Contains("/microphone:sys:winmm,dev:{0.0.1.00000000}.{abc}", spec.Arguments);
    }
}

public sealed class SunshineTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "winduo-sun-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }

    private static SessionProfile Profile() =>
        new("winduo-seat1", "winduo-seat1", DisplayProfile.PoCBaseline, new AudioProfile(), new GpuSelection(PreferredAdapterName: "NVIDIA GeForce RTX 3070"), new CpuAffinitySpec());

    private static NetworkAllocation Net() => new PortAllocator().Allocate(InstanceName.Parse("winduo-seat1"));

    [Fact]
    public void ManagedValues_UsePortFamilyAndSafeDefaults()
    {
        var v = SunshineConfigBuilder.BuildManagedValues(Profile(), Net(), _dir);
        Assert.Equal("48089", v["port"]);
        Assert.Equal("standard", v["port_profile"]);
        Assert.Equal("pc", v["origin_web_ui_allowed"]);
        Assert.Equal("disabled", v["upnp"]);
        Assert.Equal("NVIDIA GeForce RTX 3070", v["adapter_name"]);
        Assert.False(v.ContainsKey("bind_address"));
        Assert.All(v.Keys, k => Assert.Contains(k, SunshineConfigBuilder.ManagedKeys));
    }

    [Fact]
    public void Merge_PreservesUserKeysAndComments_OverwritesManaged()
    {
        string existing = "# my notes\nencoder = nvenc\nport = 1234\nfps = [60]\n";
        var managed = SunshineConfigBuilder.BuildManagedValues(Profile(), Net(), _dir);
        string merged = SunshineConfigBuilder.Merge(existing, managed);

        Assert.Contains("# my notes", merged, StringComparison.Ordinal);
        Assert.Contains("encoder = nvenc", merged, StringComparison.Ordinal);
        Assert.Contains("fps = [60]", merged, StringComparison.Ordinal);
        Assert.Contains("port = 48089", merged, StringComparison.Ordinal);
        Assert.DoesNotContain("port = 1234", merged, StringComparison.Ordinal);
        Assert.Equal(1, merged.Split('\n').Count(l => l.StartsWith("port =", StringComparison.Ordinal)));
    }

    [Fact]
    public void Merge_IsIdempotent()
    {
        var managed = SunshineConfigBuilder.BuildManagedValues(Profile(), Net(), _dir);
        string once = SunshineConfigBuilder.Merge(null, managed);
        Assert.Equal(once, SunshineConfigBuilder.Merge(once, managed));
    }

    [Fact]
    public void ManagedValues_RejectLineBreakInjection()
    {
        var p = Profile() with { Gpu = new GpuSelection(PreferredAdapterName: "x\nupnp = enabled") };
        Assert.Throws<ArgumentException>(() => SunshineConfigBuilder.BuildManagedValues(p, Net(), _dir));
    }

    [Fact]
    public async Task Adapter_WritesConfigAndTargetsUserSession()
    {
        var spec = await new SunshineAdapter(@"C:\Program Files\Sunshine\sunshine.exe").BuildLaunchSpecAsync(Profile(), Net(), 3, _dir);
        Assert.Equal(3, spec.TargetWindowsSessionId);
        Assert.True(File.Exists(Path.Combine(_dir, "sunshine.conf")));
        Assert.True(File.Exists(Path.Combine(_dir, "apps.json")));
        Assert.EndsWith("sunshine.conf", spec.Arguments[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Adapter_RefusesSessionZero()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => new SunshineAdapter("s.exe").BuildLaunchSpecAsync(Profile(), Net(), 0, _dir));
    }

    [Fact]
    public async Task Adapter_HdrWhileSdrEnforced_Refused()
    {
        var p = Profile() with { Display = DisplayProfile.PoCBaseline with { ColorMode = ColorMode.HdrExperimental } };
        await Assert.ThrowsAsync<InvalidOperationException>(() => new SunshineAdapter("s.exe").BuildLaunchSpecAsync(p, Net(), 2, _dir));
    }
}
