using WinDuo.Core.Domain;

namespace WinDuo.Core.Services;

/// <summary>
/// Allocates an isolated loopback IPv4 address (starting at <c>127.0.0.2</c>) and a
/// non-overlapping Sunshine port family per <c>winduo-*</c> instance.
/// </summary>
/// <remarks>
/// Sunshine derives every port from its configured base port <c>P</c> (default 47989):
/// HTTPS P-5, HTTP P, Web UI P+1, video P+9, control P+10, audio P+11, RTSP P+21.
/// The default base (48089) and stride (100) keep slot 0 clear of a host Sunshine
/// running on its stock 47984-48010 range.
/// </remarks>
public sealed class PortAllocator
{
    public const int DefaultBasePort = 48089;
    public const int DefaultStride = 100;
    public const int MaxSlots = 64;

    /// <summary>Lowest offset used relative to the base port (HTTPS = P-5).</summary>
    public const int LowestOffset = -5;

    /// <summary>Highest offset used relative to the base port (RTSP = P+21).</summary>
    public const int HighestOffset = 21;

    private readonly int _basePort;
    private readonly int _stride;
    private readonly int _rdpPort;
    private readonly Lock _sync = new();
    private readonly Dictionary<string, int> _slotByInstance = new(StringComparer.Ordinal);

    public PortAllocator(int baseSunshinePort = DefaultBasePort, int portBlockStride = DefaultStride, int rdpPort = 3389)
    {
        if (baseSunshinePort is < 1029 or > 60000)
        {
            throw new ArgumentOutOfRangeException(nameof(baseSunshinePort), "Base port must be between 1029 and 60000.");
        }

        if (portBlockStride < HighestOffset - LowestOffset + 1)
        {
            throw new ArgumentOutOfRangeException(nameof(portBlockStride), "Port block stride is too small; Sunshine port families would overlap.");
        }

        if (rdpPort is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(rdpPort));
        }

        _basePort = baseSunshinePort;
        _stride = portBlockStride;
        _rdpPort = rdpPort;
    }

    public NetworkAllocation Allocate(InstanceName instance)
    {
        lock (_sync)
        {
            if (!_slotByInstance.TryGetValue(instance.Value, out int slot))
            {
                slot = FindLowestFreeSlot();
                _slotByInstance[instance.Value] = slot;
            }

            return BuildAllocation(slot);
        }
    }

    public bool Release(InstanceName instance)
    {
        lock (_sync)
        {
            return _slotByInstance.Remove(instance.Value);
        }
    }

    public NetworkAllocation? GetAllocation(InstanceName instance)
    {
        lock (_sync)
        {
            return _slotByInstance.TryGetValue(instance.Value, out int slot) ? BuildAllocation(slot) : null;
        }
    }

    public IReadOnlyDictionary<string, NetworkAllocation> GetAllAllocations()
    {
        lock (_sync)
        {
            return _slotByInstance.ToDictionary(kv => kv.Key, kv => BuildAllocation(kv.Value), StringComparer.Ordinal);
        }
    }

    private int FindLowestFreeSlot()
    {
        var used = new HashSet<int>(_slotByInstance.Values);
        for (int slot = 0; slot < MaxSlots; slot++)
        {
            if (used.Contains(slot))
            {
                continue;
            }

            if (_basePort + (slot * _stride) + HighestOffset > 65535)
            {
                break;
            }

            return slot;
        }

        throw new InvalidOperationException("No free WinDuo network slots available.");
    }

    private NetworkAllocation BuildAllocation(int slot)
    {
        // Slot 0 -> 127.0.0.2; 127.0.0.1 stays with the host console session.
        string loopback = $"127.0.0.{slot + 2}";
        int p = _basePort + (slot * _stride);

        return new NetworkAllocation(
            LoopbackAddress: loopback,
            RdpPort: _rdpPort,
            SunshineBasePort: p,
            SunshineHttpsPort: p - 5,
            SunshineWebUiPort: p + 1,
            SunshineRtspPort: p + 21,
            SunshineVideoPort: p + 9,
            SunshineAudioPort: p + 11,
            SunshineControlPort: p + 10);
    }
}
