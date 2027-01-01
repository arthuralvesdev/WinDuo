using System.Globalization;
using System.Xml.Linq;
using WinDuo.Core.Domain;

namespace WinDuo.Core.Services;

/// <summary>Raw GPU adapter snapshot collected from DXGI + SetupAPI before domain normalization.</summary>
public sealed record RawGpuAdapterSnapshot(
    uint VendorId,
    uint DeviceId,
    int LuidHigh,
    uint LuidLow,
    string Description,
    ulong DedicatedVideoMemoryBytes,
    bool IsSoftwareAdapter,
    int PciBus = 0,
    int PciDevice = 0,
    int PciFunction = 0);

/// <summary>Raw active display target snapshot collected from Windows DisplayConfig.</summary>
public sealed record RawDisplayTargetSnapshot(
    string DeviceName,
    string? FriendlyName,
    int Width,
    int Height,
    uint RefreshNumerator,
    uint RefreshDenominator,
    int? MinRelativeDpi,
    int? CurRelativeDpi,
    int? MaxRelativeDpi,
    bool HdrEnabled,
    uint OutputTechnology,
    int? FallbackDpiScalePercent = null);

/// <summary>Raw CoreAudio endpoint snapshot collected from IMMDeviceEnumerator.</summary>
public sealed record RawAudioEndpointSnapshot(
    string EndpointId,
    string? FriendlyName,
    bool IsCapture,
    bool IsDefault);

/// <summary>Event record extracted from the Windows Application Event Log for TermWrap inspection.</summary>
public sealed record TermWrapEventRecord(
    DateTimeOffset TimestampUtc,
    string ProviderName,
    int EventId,
    string Message);

/// <summary>
/// Pure, OS-independent interpreter that converts raw Windows hardware/Event Log probe snapshots
/// into <see cref="HostCapabilities"/> domain models. Keeps <c>null</c> whenever a subsystem was
/// not readable so WinDuo Doctor emits <c>Unknown</c> rather than fabricated pass/fail results.
/// </summary>
public static class HostProbeInterpreter
{
    private const uint VendorNvidia = 0x10DE;
    private const uint VendorAmd = 0x1002;
    private const uint VendorAmdAlt = 0x1022;
    private const uint VendorIntel = 0x8086;
    private const uint VendorMicrosoft = 0x1414;

    private const uint OutputTechIndirectWired = 16;
    private const uint OutputTechIndirectVirtual = 17;

    // Standard Windows DisplayConfig relative DPI scale percentages.
    private static readonly int[] DisplayConfigDpiTable =
        [100, 125, 150, 175, 200, 225, 250, 300, 350, 400, 450, 500];

    private static readonly string[] VirtualDisplayKeywords =
        ["indirect", "virtual", "iddsample", "parsec", "vdd", "spacedesk", "mtt"];

    private static readonly string[] TermWrapSuccessKeywords =
    [
        "offset found",
        "offset matched",
        "offsets matched",
        "successfully patched",
        "patched termsrv",
        "hook installed",
        "pattern matched",
        "loaded offsets",
        "initialized successfully",
        "multi-session enabled"
    ];

    private static readonly string[] TermWrapFailureKeywords =
    [
        "offset not found",
        "failed to find offset",
        "offset mismatch",
        "unsupported version",
        "unsupported build",
        "patch failed",
        "unable to patch",
        "incompatible",
        "cannot find pattern",
        "error finding offset",
        "failed to patch"
    ];

    public static IReadOnlyList<GpuAdapterInfo>? InterpretGpus(IReadOnlyList<RawGpuAdapterSnapshot>? rawAdapters)
    {
        if (rawAdapters is null)
        {
            return null;
        }

        bool hasHardwareAdapter = rawAdapters.Any(a => !a.IsSoftwareAdapter);
        var filtered = hasHardwareAdapter
            ? rawAdapters.Where(a => !a.IsSoftwareAdapter)
            : rawAdapters;

        var results = new List<GpuAdapterInfo>();
        foreach (var raw in filtered)
        {
            string vendor = MapVendorName(raw.VendorId);
            string name = string.IsNullOrWhiteSpace(raw.Description) ? $"{vendor} GPU" : raw.Description.Trim();
            long vramMb = checked((long)(raw.DedicatedVideoMemoryBytes / (1024UL * 1024UL)));
            string luid = $"0x{unchecked((uint)raw.LuidHigh):X8}-0x{raw.LuidLow:X8}";
            bool supportsHwEnc = !raw.IsSoftwareAdapter && raw.VendorId is VendorNvidia or VendorAmd or VendorAmdAlt or VendorIntel;
            bool isIntegrated = ClassifyIntegratedGpu(raw, name, vramMb);

            results.Add(new GpuAdapterInfo(
                Luid: luid,
                Name: name,
                Vendor: vendor,
                DedicatedVideoMemoryMb: vramMb,
                PciBus: raw.PciBus,
                PciDevice: raw.PciDevice,
                PciFunction: raw.PciFunction,
                SupportsHardwareEncoding: supportsHwEnc,
                IsIntegrated: isIntegrated));
        }

        return results;
    }

    public static IReadOnlyList<DisplayTopologyInfo>? InterpretDisplays(IReadOnlyList<RawDisplayTargetSnapshot>? rawDisplays)
    {
        if (rawDisplays is null)
        {
            return null;
        }

        var results = new List<DisplayTopologyInfo>(rawDisplays.Count);
        foreach (var raw in rawDisplays)
        {
            if (raw.Width <= 0 || raw.Height <= 0)
            {
                continue;
            }

            string deviceName = string.IsNullOrWhiteSpace(raw.DeviceName)
                ? (string.IsNullOrWhiteSpace(raw.FriendlyName) ? "DISPLAY" : raw.FriendlyName.Trim())
                : raw.DeviceName.Trim();

            int refreshHz = raw.RefreshDenominator > 0
                ? (int)Math.Round((double)raw.RefreshNumerator / raw.RefreshDenominator)
                : 0;

            int dpiScale = ComputeDisplayConfigDpiPercent(
                raw.MinRelativeDpi,
                raw.CurRelativeDpi,
                raw.MaxRelativeDpi,
                raw.FallbackDpiScalePercent);

            bool isVirtual = IsVirtualDisplay(raw.OutputTechnology, raw.DeviceName, raw.FriendlyName);

            results.Add(new DisplayTopologyInfo(
                DeviceName: deviceName,
                Width: raw.Width,
                Height: raw.Height,
                RefreshRateHz: refreshHz,
                DpiScalePercent: dpiScale,
                IsVirtualDisplay: isVirtual,
                HdrEnabled: raw.HdrEnabled));
        }

        return results;
    }

    public static IReadOnlyList<AudioEndpointInfo>? InterpretAudioEndpoints(IReadOnlyList<RawAudioEndpointSnapshot>? rawEndpoints)
    {
        if (rawEndpoints is null)
        {
            return null;
        }

        var results = new List<AudioEndpointInfo>(rawEndpoints.Count);
        foreach (var raw in rawEndpoints)
        {
            if (string.IsNullOrWhiteSpace(raw.EndpointId))
            {
                continue;
            }

            string id = raw.EndpointId.Trim();
            string name = string.IsNullOrWhiteSpace(raw.FriendlyName) ? id : raw.FriendlyName.Trim();

            results.Add(new AudioEndpointInfo(
                EndpointId: id,
                FriendlyName: name,
                IsCapture: raw.IsCapture,
                IsDefault: raw.IsDefault));
        }

        return results;
    }

    /// <summary>
    /// Evaluates Windows Application Event Log entries for TermWrap offset status.
    /// Returns <c>true</c> if the most recent relevant event confirms offset match, <c>false</c>
    /// if the most recent relevant event indicates mismatch/incompatibility, or <c>null</c> if no
    /// conclusive TermWrap event is available.
    /// </summary>
    public static bool? EvaluateTermWrapOffsetMatched(IReadOnlyList<TermWrapEventRecord>? events)
    {
        if (events is null || events.Count == 0)
        {
            return null;
        }

        foreach (var ev in events.OrderByDescending(e => e.TimestampUtc))
        {
            bool isTermWrap =
                ev.ProviderName.Contains("TermWrap", StringComparison.OrdinalIgnoreCase) ||
                ev.Message.Contains("TermWrap", StringComparison.OrdinalIgnoreCase) ||
                ev.Message.Contains("termsrv", StringComparison.OrdinalIgnoreCase);

            if (!isTermWrap)
            {
                continue;
            }

            if (TermWrapFailureKeywords.Any(k => ev.Message.Contains(k, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            if (TermWrapSuccessKeywords.Any(k => ev.Message.Contains(k, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return null;
    }

    /// <summary>Parses a rendered Windows Event Log XML string into a <see cref="TermWrapEventRecord"/>.</summary>
    public static TermWrapEventRecord? TryParseEventXml(string? eventXml)
    {
        if (string.IsNullOrWhiteSpace(eventXml))
        {
            return null;
        }

        try
        {
            var doc = XDocument.Parse(eventXml);
            var root = doc.Root;
            if (root is null)
            {
                return null;
            }

            var ns = root.Name.Namespace;
            var system = root.Element(ns + "System");
            if (system is null)
            {
                return null;
            }

            string providerName = system.Element(ns + "Provider")?.Attribute("Name")?.Value ?? string.Empty;
            int eventId = int.TryParse(system.Element(ns + "EventID")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id)
                ? id
                : 0;

            string? systemTime = system.Element(ns + "TimeCreated")?.Attribute("SystemTime")?.Value;
            DateTimeOffset timestamp = DateTimeOffset.TryParse(
                systemTime,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsedTime)
                ? parsedTime
                : DateTimeOffset.MinValue;

            var eventData = root.Element(ns + "EventData");
            var dataParts = eventData?
                .Elements(ns + "Data")
                .Select(e => e.Value?.Trim())
                .Where(v => !string.IsNullOrEmpty(v))
                .ToList() ?? [];

            string message = string.Join(" | ", dataParts);
            return new TermWrapEventRecord(timestamp, providerName, eventId, message);
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }

    public static int ComputeDisplayConfigDpiPercent(
        int? minRelativeDpi,
        int? curRelativeDpi,
        int? maxRelativeDpi,
        int? fallbackDpiPercent = null)
    {
        if (minRelativeDpi is int min && curRelativeDpi is int cur)
        {
            int recommendedIndex = -min;
            int currentIndex = recommendedIndex + cur;
            if (maxRelativeDpi is int max && cur > max)
            {
                currentIndex = recommendedIndex + max;
            }

            int clamped = Math.Clamp(currentIndex, 0, DisplayConfigDpiTable.Length - 1);
            return DisplayConfigDpiTable[clamped];
        }

        return fallbackDpiPercent is > 0 ? fallbackDpiPercent.Value : 100;
    }

    public static string MapVendorName(uint vendorId) =>
        vendorId switch
        {
            VendorNvidia => "NVIDIA",
            VendorAmd or VendorAmdAlt => "AMD",
            VendorIntel => "Intel",
            VendorMicrosoft => "Microsoft",
            _ => $"0x{vendorId:X4}"
        };

    private static bool ClassifyIntegratedGpu(RawGpuAdapterSnapshot raw, string name, long vramMb)
    {
        if (raw.IsSoftwareAdapter || raw.VendorId == VendorMicrosoft)
        {
            return true;
        }

        if (raw.VendorId == VendorIntel)
        {
            // Intel Arc discrete GPUs typically report >= 2048 MB dedicated VRAM and "Arc".
            bool isArcDiscrete = name.Contains("Arc", StringComparison.OrdinalIgnoreCase) && vramMb >= 2048;
            return !isArcDiscrete;
        }

        if (raw.VendorId is VendorAmd or VendorAmdAlt)
        {
            if (vramMb <= 512 &&
                (name.Contains("Radeon(TM) Graphics", StringComparison.OrdinalIgnoreCase) ||
                 name.Contains("Radeon Graphics", StringComparison.OrdinalIgnoreCase) ||
                 name.Contains("Vega", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsVirtualDisplay(uint outputTechnology, string? deviceName, string? friendlyName)
    {
        if (outputTechnology is OutputTechIndirectWired or OutputTechIndirectVirtual)
        {
            return true;
        }

        foreach (string keyword in VirtualDisplayKeywords)
        {
            if ((!string.IsNullOrEmpty(friendlyName) && friendlyName.Contains(keyword, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(deviceName) && deviceName.Contains(keyword, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }
}
