using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using WinDuo.Core.Watchdog;

namespace WinDuo.Windows.Native;

/// <summary>
/// Native Windows 11 PDH probe for per-process GPU engine utilization, video encoder activity,
/// and dedicated VRAM allocation (#3). Fails closed per counter family (returning <c>null</c>
/// rather than zero when a counter cannot be read).
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed partial class WindowsPdhGpuProbe(TimeSpan? sampleInterval = null) : IProcessGpuTelemetrySource
{
    private const uint PdhFmtDouble = 0x00000200;
    private const uint PdhMoreData = 0x800007D2;
    private const string GpuEngineCounterPath = @"\GPU Engine(*)\Utilization Percentage";
    private const string GpuMemoryCounterPath = @"\GPU Process Memory(*)\Dedicated Usage";

    private readonly TimeSpan _sampleInterval = sampleInterval ?? TimeSpan.FromMilliseconds(100);

    public async Task<ProcessGpuSnapshot> SampleProcessGpuAsync(int processId, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("WindowsPdhGpuProbe requires Windows 11.");
        }

        IntPtr query = IntPtr.Zero;
        try
        {
            if (PdhOpenQueryW(null, IntPtr.Zero, out query) != 0 || query == IntPtr.Zero)
            {
                return PdhGpuCounterParser.ParseProcessMetrics(processId, null, null);
            }

            bool hasEngine = PdhAddEnglishCounterW(query, GpuEngineCounterPath, IntPtr.Zero, out IntPtr engineCounter) == 0;
            bool hasMemory = PdhAddEnglishCounterW(query, GpuMemoryCounterPath, IntPtr.Zero, out IntPtr memoryCounter) == 0;

            if (!hasEngine && !hasMemory)
            {
                return PdhGpuCounterParser.ParseProcessMetrics(processId, null, null);
            }

            if (PdhCollectQueryData(query) != 0)
            {
                return PdhGpuCounterParser.ParseProcessMetrics(processId, null, null);
            }

            if (hasEngine && _sampleInterval > TimeSpan.Zero)
            {
                // PDH rate counters require two samples separated by a short interval.
                await Task.Delay(_sampleInterval, cancellationToken);
                if (PdhCollectQueryData(query) != 0)
                {
                    hasEngine = false;
                }
            }

            IReadOnlyList<PdhCounterSample>? engineSamples = hasEngine ? ReadDoubleCounterArray(engineCounter) : null;
            IReadOnlyList<PdhCounterSample>? memorySamples = hasMemory ? ReadDoubleCounterArray(memoryCounter) : null;

            return PdhGpuCounterParser.ParseProcessMetrics(processId, engineSamples, memorySamples);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
#pragma warning disable CA1031 // Fail-closed: transient PDH failures return null fields, never invented zeros.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return new ProcessGpuSnapshot(
                AdapterLuid: null,
                GpuUtilizationPercent: null,
                AllocatedVramMb: null,
                EncoderSessionActive: null,
                DiagnosticNote: $"PDH GPU probe failed: {ex.Message}");
        }
        finally
        {
            if (query != IntPtr.Zero)
            {
                _ = PdhCloseQuery(query);
            }
        }
    }

    private static List<PdhCounterSample>? ReadDoubleCounterArray(IntPtr counterHandle)
    {
        uint bufferSize = 0;
        uint itemCount = 0;
        uint status = PdhGetFormattedCounterArrayW(counterHandle, PdhFmtDouble, ref bufferSize, ref itemCount, IntPtr.Zero);
        if (status != PdhMoreData || bufferSize == 0)
        {
            return status == 0 ? [] : null;
        }

        IntPtr buffer = Marshal.AllocHGlobal(checked((int)bufferSize));
        try
        {
            status = PdhGetFormattedCounterArrayW(counterHandle, PdhFmtDouble, ref bufferSize, ref itemCount, buffer);
            if (status != 0)
            {
                return null;
            }

            int itemSize = Marshal.SizeOf<PdhFmtCounterValueItemDouble>();
            var samples = new List<PdhCounterSample>((int)itemCount);
            for (int i = 0; i < itemCount; i++)
            {
                var item = Marshal.PtrToStructure<PdhFmtCounterValueItemDouble>(buffer + (i * itemSize));
                if (item.Value.CStatus != 0 || item.NamePtr == IntPtr.Zero)
                {
                    continue;
                }

                string? name = Marshal.PtrToStringUni(item.NamePtr);
                if (!string.IsNullOrWhiteSpace(name))
                {
                    samples.Add(new PdhCounterSample(name, item.Value.DoubleValue));
                }
            }

            return samples;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFmtCounterValueDouble
    {
        public uint CStatus;
        public double DoubleValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFmtCounterValueItemDouble
    {
        public IntPtr NamePtr;
        public PdhFmtCounterValueDouble Value;
    }

    [LibraryImport("pdh.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint PdhOpenQueryW(string? dataSource, IntPtr userData, out IntPtr query);

    [LibraryImport("pdh.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint PdhAddEnglishCounterW(IntPtr query, string fullCounterPath, IntPtr userData, out IntPtr counter);

    [LibraryImport("pdh.dll")]
    private static partial uint PdhCollectQueryData(IntPtr query);

    [LibraryImport("pdh.dll")]
    private static partial uint PdhGetFormattedCounterArrayW(
        IntPtr counter,
        uint format,
        ref uint bufferSize,
        ref uint itemCount,
        IntPtr itemBuffer);

    [LibraryImport("pdh.dll")]
    private static partial uint PdhCloseQuery(IntPtr query);
}
