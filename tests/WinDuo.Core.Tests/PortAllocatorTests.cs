using WinDuo.Core.Domain;
using WinDuo.Core.Services;
using Xunit;

namespace WinDuo.Core.Tests;

public sealed class PortAllocatorTests
{
    private static InstanceName N(string s) => InstanceName.Parse(s);

    private static int[] Ports(NetworkAllocation a) =>
    [
        a.SunshineHttpsPort, a.SunshineBasePort, a.SunshineWebUiPort, a.SunshineVideoPort,
        a.SunshineControlPort, a.SunshineAudioPort, a.SunshineRtspPort
    ];

    [Fact]
    public void Allocate_FirstInstance_Uses127002AndSunshineLayout()
    {
        var alloc = new PortAllocator().Allocate(N("winduo-seat1"));

        Assert.Equal("127.0.0.2", alloc.LoopbackAddress);
        Assert.Equal(48089, alloc.SunshineBasePort);
        Assert.Equal(48084, alloc.SunshineHttpsPort);
        Assert.Equal(48090, alloc.SunshineWebUiPort);
        Assert.Equal(48098, alloc.SunshineVideoPort);
        Assert.Equal(48099, alloc.SunshineControlPort);
        Assert.Equal(48100, alloc.SunshineAudioPort);
        Assert.Equal(48110, alloc.SunshineRtspPort);
    }

    [Fact]
    public void Allocate_FirstInstance_DoesNotOverlapStockHostSunshine()
    {
        // Stock Sunshine on the console uses 47984..48010.
        var alloc = new PortAllocator().Allocate(N("winduo-seat1"));
        Assert.All(Ports(alloc), p => Assert.True(p > 48010));
    }

    [Fact]
    public void Allocate_IsIdempotentPerInstance()
    {
        var allocator = new PortAllocator();
        Assert.Equal(allocator.Allocate(N("winduo-a")), allocator.Allocate(N("winduo-a")));
    }

    [Fact]
    public void Allocate_ManyInstances_NeverOverlap()
    {
        var allocator = new PortAllocator();
        var seen = new HashSet<int>();
        var addresses = new HashSet<string>();
        for (int i = 0; i < 16; i++)
        {
            var a = allocator.Allocate(N($"winduo-s{i}"));
            Assert.True(addresses.Add(a.LoopbackAddress));
            Assert.All(Ports(a), p => Assert.True(seen.Add(p), $"port {p} reused"));
        }
    }

    [Fact]
    public void Release_FreesSlotForReuse()
    {
        var allocator = new PortAllocator();
        var a = allocator.Allocate(N("winduo-a"));
        allocator.Allocate(N("winduo-b"));
        Assert.True(allocator.Release(N("winduo-a")));
        Assert.Null(allocator.GetAllocation(N("winduo-a")));
        var c = allocator.Allocate(N("winduo-c"));
        Assert.Equal(a.LoopbackAddress, c.LoopbackAddress);
        Assert.False(allocator.Release(N("winduo-a")));
    }

    [Fact]
    public void Allocate_ExhaustsAtMaxSlots()
    {
        var allocator = new PortAllocator();
        for (int i = 0; i < PortAllocator.MaxSlots; i++)
        {
            allocator.Allocate(N($"winduo-s{i}"));
        }

        Assert.Throws<InvalidOperationException>(() => allocator.Allocate(N("winduo-extra")));
    }

    [Theory]
    [InlineData(80, 100)]
    [InlineData(48089, 10)]
    public void Constructor_RejectsUnsafeSettings(int basePort, int stride)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PortAllocator(basePort, stride));
    }

    [Fact]
    public async Task Allocate_ConcurrentCalls_AreConsistent()
    {
        var allocator = new PortAllocator();
        var tasks = Enumerable.Range(0, 32).Select(i => Task.Run(() => allocator.Allocate(N($"winduo-c{i}"))));
        var results = await Task.WhenAll(tasks);
        Assert.Equal(32, results.Select(r => r.LoopbackAddress).Distinct().Count());
    }
}
