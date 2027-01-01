using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using WinDuo.Core.Services;

namespace WinDuo.Windows.Native;

/// <summary>
/// Native Windows 11 hardware and Event Log probes for WinDuo Doctor (#2).
/// Every probe fails closed by returning <c>null</c> on error so Doctor reports
/// <c>DiagnosticSeverity.Unknown</c> rather than fabricated values.
/// </summary>
[SupportedOSPlatform("windows")]
internal static partial class WindowsHardwareProbes
{
    private const uint DxgiAdapterFlagSoftware = 2;
    private const uint DxgiErrorNotFound = 0x887A0002;

    private const uint DigcfPresent = 0x00000002;
    private const uint SpdrpHardwareId = 0x00000001;
    private const uint SpdrpBusNumber = 0x00000015;
    private const uint SpdrpAddress = 0x0000001C;

    private const uint QdcOnlyActivePaths = 0x00000002;
    private const uint DisplayConfigModeInfoTypeSource = 1;
    private const uint DisplayConfigModeInfoTypeTarget = 2;
    private const uint DisplayConfigPathModeIdxInvalid = 0xFFFFFFFF;
    private const int DisplayConfigDeviceInfoGetSourceName = 1;
    private const int DisplayConfigDeviceInfoGetTargetName = 2;
    private const int DisplayConfigDeviceInfoGetAdvancedColorInfo = 9;
    private const int DisplayConfigDeviceInfoGetDpiScale = -3;

    private const uint CoinitMultithreaded = 0x0;
    private const uint ClsctxAll = 23;
    private const int ERender = 0;
    private const int ECapture = 1;
    private const int EConsole = 0;
    private const uint DeviceStateActive = 0x00000001;
    private const uint StgmRead = 0x00000000;
    private const ushort VtLpwstr = 31;

    private const uint EvtQueryChannelPath = 0x1;
    private const uint EvtQueryReverseDirection = 0x200;
    private const int EvtRenderEventXml = 1;

    private static readonly Guid IidIdxgiFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid GuidDevClassDisplay = new("4d36e968-e325-11ce-bfc1-08002be10318");
    private static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidIMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly PropertyKey PkeyDeviceFriendlyName = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 14);

    [GeneratedRegex(@"VEN_([0-9A-Fa-f]{4})&DEV_([0-9A-Fa-f]{4})", RegexOptions.CultureInvariant)]
    private static partial Regex PciVenDevRegex();

    internal static IReadOnlyList<RawGpuAdapterSnapshot>? ProbeGpus()
    {
        try
        {
            var pciLocations = QueryDisplayPciLocations();
            var usedPciKeys = new HashSet<int>();
            var results = new List<RawGpuAdapterSnapshot>();

            Guid iid = IidIdxgiFactory1;
            int hr = CreateDXGIFactory1(ref iid, out IntPtr factoryPtr);
            if (hr < 0 || factoryPtr == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                unsafe
                {
                    IntPtr* factoryVtbl = *(IntPtr**)factoryPtr;
                    var enumAdapters1 = (delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)factoryVtbl[12];

                    for (uint idx = 0; ; idx++)
                    {
                        int enumHr = enumAdapters1(factoryPtr, idx, out IntPtr adapterPtr);
                        if (unchecked((uint)enumHr) == DxgiErrorNotFound)
                        {
                            break;
                        }

                        if (enumHr < 0 || adapterPtr == IntPtr.Zero)
                        {
                            break;
                        }

                        try
                        {
                            IntPtr* adapterVtbl = *(IntPtr**)adapterPtr;
                            var getDesc1 = (delegate* unmanaged[Stdcall]<IntPtr, out DxgiAdapterDesc1, int>)adapterVtbl[10];
                            if (getDesc1(adapterPtr, out var desc) < 0)
                            {
                                continue;
                            }

                            string description = ExtractFixedUtf16(desc.Description, 128);
                            bool isSoftware = (desc.Flags & DxgiAdapterFlagSoftware) != 0;
                            (int bus, int dev, int func) = MatchPciLocation(pciLocations, usedPciKeys, desc.VendorId, desc.DeviceId);

                            results.Add(new RawGpuAdapterSnapshot(
                                VendorId: desc.VendorId,
                                DeviceId: desc.DeviceId,
                                LuidHigh: desc.AdapterLuid.HighPart,
                                LuidLow: desc.AdapterLuid.LowPart,
                                Description: description,
                                DedicatedVideoMemoryBytes: desc.DedicatedVideoMemory,
                                IsSoftwareAdapter: isSoftware,
                                PciBus: bus,
                                PciDevice: dev,
                                PciFunction: func));
                        }
                        finally
                        {
                            ComRelease(adapterPtr);
                        }
                    }
                }
            }
            finally
            {
                ComRelease(factoryPtr);
            }

            return results;
        }
#pragma warning disable CA1031 // Fail-closed: any native failure returns null so Doctor emits Unknown.
        catch
#pragma warning restore CA1031
        {
            return null;
        }
    }

    internal static IReadOnlyList<RawDisplayTargetSnapshot>? ProbeDisplays()
    {
        try
        {
            int status = GetDisplayConfigBufferSizes(QdcOnlyActivePaths, out uint pathCount, out uint modeCount);
            if (status != 0 || pathCount == 0)
            {
                return status == 0 ? [] : null;
            }

            var paths = new DisplayConfigPathInfo[pathCount];
            var modes = new DisplayConfigModeInfo[modeCount];
            status = QueryDisplayConfig(QdcOnlyActivePaths, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
            if (status != 0)
            {
                return null;
            }

            var results = new List<RawDisplayTargetSnapshot>((int)pathCount);
            for (int i = 0; i < pathCount; i++)
            {
                var path = paths[i];

                int width = 0;
                int height = 0;
                if (path.SourceInfo.ModeInfoIdx != DisplayConfigPathModeIdxInvalid && path.SourceInfo.ModeInfoIdx < modeCount)
                {
                    var srcMode = modes[path.SourceInfo.ModeInfoIdx];
                    if (srcMode.InfoType == DisplayConfigModeInfoTypeSource)
                    {
                        width = unchecked((int)srcMode.Data0);
                        height = unchecked((int)srcMode.Data1);
                    }
                }

                uint refreshNum = path.TargetInfo.RefreshRate.Numerator;
                uint refreshDen = path.TargetInfo.RefreshRate.Denominator;
                if ((refreshDen == 0 || refreshNum == 0) &&
                    path.TargetInfo.ModeInfoIdx != DisplayConfigPathModeIdxInvalid &&
                    path.TargetInfo.ModeInfoIdx < modeCount)
                {
                    var tgtMode = modes[path.TargetInfo.ModeInfoIdx];
                    if (tgtMode.InfoType == DisplayConfigModeInfoTypeTarget)
                    {
                        refreshNum = tgtMode.Data4;
                        refreshDen = tgtMode.Data5;
                    }
                }

                string? sourceName = TryGetSourceDeviceName(path.SourceInfo.AdapterId, path.SourceInfo.Id);
                string? friendlyName = TryGetTargetFriendlyName(path.TargetInfo.AdapterId, path.TargetInfo.Id);
                bool hdrEnabled = TryGetHdrEnabled(path.TargetInfo.AdapterId, path.TargetInfo.Id);
                (int? minDpi, int? curDpi, int? maxDpi) = TryGetRelativeDpiScale(path.SourceInfo.AdapterId, path.SourceInfo.Id);

                results.Add(new RawDisplayTargetSnapshot(
                    DeviceName: sourceName ?? $"DISPLAY{i + 1}",
                    FriendlyName: friendlyName,
                    Width: width,
                    Height: height,
                    RefreshNumerator: refreshNum,
                    RefreshDenominator: refreshDen,
                    MinRelativeDpi: minDpi,
                    CurRelativeDpi: curDpi,
                    MaxRelativeDpi: maxDpi,
                    HdrEnabled: hdrEnabled,
                    OutputTechnology: path.TargetInfo.OutputTechnology));
            }

            return results;
        }
#pragma warning disable CA1031 // Fail-closed: any native failure returns null so Doctor emits Unknown.
        catch
#pragma warning restore CA1031
        {
            return null;
        }
    }

    internal static IReadOnlyList<RawAudioEndpointSnapshot>? ProbeAudioEndpoints()
    {
        bool comInitialized = false;
        try
        {
            int initHr = CoInitializeEx(IntPtr.Zero, CoinitMultithreaded);
            comInitialized = initHr is 0 or 1; // S_OK or S_FALSE

            Guid clsid = ClsidMMDeviceEnumerator;
            Guid iid = IidIMMDeviceEnumerator;
            int hr = CoCreateInstance(ref clsid, IntPtr.Zero, ClsctxAll, ref iid, out IntPtr enumeratorPtr);
            if (hr < 0 || enumeratorPtr == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                var results = new List<RawAudioEndpointSnapshot>();
                EnumerateAudioFlow(enumeratorPtr, ERender, isCapture: false, results);
                EnumerateAudioFlow(enumeratorPtr, ECapture, isCapture: true, results);
                return results;
            }
            finally
            {
                ComRelease(enumeratorPtr);
            }
        }
#pragma warning disable CA1031 // Fail-closed: any native failure returns null so Doctor emits Unknown.
        catch
#pragma warning restore CA1031
        {
            return null;
        }
        finally
        {
            if (comInitialized)
            {
                CoUninitialize();
            }
        }
    }

    internal static IReadOnlyList<TermWrapEventRecord>? ProbeTermWrapEvents(int maxEvents = 25)
    {
        try
        {
            IntPtr query = EvtQuery(
                IntPtr.Zero,
                "Application",
                "*[System[Provider[@Name='TermWrap']]]",
                EvtQueryChannelPath | EvtQueryReverseDirection);

            if (query == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                var records = new List<TermWrapEventRecord>();
                IntPtr[] handles = new IntPtr[Math.Min(maxEvents, 32)];
                while (records.Count < maxEvents &&
                       EvtNext(query, (uint)handles.Length, handles, 2000, 0, out uint returned) &&
                       returned > 0)
                {
                    for (int i = 0; i < returned; i++)
                    {
                        try
                        {
                            string? xml = TryRenderEventXml(handles[i]);
                            var parsed = HostProbeInterpreter.TryParseEventXml(xml);
                            if (parsed is not null)
                            {
                                records.Add(parsed);
                            }
                        }
                        finally
                        {
                            _ = EvtClose(handles[i]);
                        }
                    }
                }

                return records;
            }
            finally
            {
                _ = EvtClose(query);
            }
        }
#pragma warning disable CA1031 // Fail-closed: any native failure returns null so Doctor emits Unknown.
        catch
#pragma warning restore CA1031
        {
            return null;
        }
    }

    private static List<(uint VendorId, uint DeviceId, int Bus, int Device, int Function)> QueryDisplayPciLocations()
    {
        var results = new List<(uint, uint, int, int, int)>();
        Guid displayClass = GuidDevClassDisplay;
        IntPtr devInfoSet = SetupDiGetClassDevsW(ref displayClass, null, IntPtr.Zero, DigcfPresent);
        if (devInfoSet == IntPtr.Zero || devInfoSet == new IntPtr(-1))
        {
            return results;
        }

        try
        {
            var devInfo = new SpDevinfoData { CbSize = (uint)Marshal.SizeOf<SpDevinfoData>() };
            for (uint index = 0; SetupDiEnumDeviceInfo(devInfoSet, index, ref devInfo); index++)
            {
                string? hwId = TryReadSetupStringProperty(devInfoSet, ref devInfo, SpdrpHardwareId);
                if (string.IsNullOrWhiteSpace(hwId))
                {
                    continue;
                }

                var match = PciVenDevRegex().Match(hwId);
                if (!match.Success)
                {
                    continue;
                }

                uint ven = uint.Parse(match.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                uint dev = uint.Parse(match.Groups[2].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                uint bus = TryReadSetupDwordProperty(devInfoSet, ref devInfo, SpdrpBusNumber) ?? 0;
                uint addr = TryReadSetupDwordProperty(devInfoSet, ref devInfo, SpdrpAddress) ?? 0;
                int pciDev = unchecked((int)((addr >> 16) & 0xFFFF));
                int pciFunc = unchecked((int)(addr & 0xFFFF));
                results.Add((ven, dev, unchecked((int)bus), pciDev, pciFunc));
            }
        }
        finally
        {
            _ = SetupDiDestroyDeviceInfoList(devInfoSet);
        }

        return results;
    }

    private static (int Bus, int Device, int Function) MatchPciLocation(
        List<(uint VendorId, uint DeviceId, int Bus, int Device, int Function)> locations,
        HashSet<int> usedIndices,
        uint vendorId,
        uint deviceId)
    {
        for (int i = 0; i < locations.Count; i++)
        {
            if (usedIndices.Contains(i))
            {
                continue;
            }

            if (locations[i].VendorId == vendorId && locations[i].DeviceId == deviceId)
            {
                usedIndices.Add(i);
                return (locations[i].Bus, locations[i].Device, locations[i].Function);
            }
        }

        return (0, 0, 0);
    }

    private static uint? TryReadSetupDwordProperty(IntPtr devInfoSet, ref SpDevinfoData devInfo, uint property)
    {
        byte[] buffer = new byte[4];
        if (!SetupDiGetDeviceRegistryPropertyW(devInfoSet, ref devInfo, property, out _, buffer, (uint)buffer.Length, out _))
        {
            return null;
        }

        return BitConverter.ToUInt32(buffer, 0);
    }

    private static string? TryReadSetupStringProperty(IntPtr devInfoSet, ref SpDevinfoData devInfo, uint property)
    {
        _ = SetupDiGetDeviceRegistryPropertyW(devInfoSet, ref devInfo, property, out _, null, 0, out uint required);
        if (required == 0)
        {
            return null;
        }

        byte[] buffer = new byte[required];
        if (!SetupDiGetDeviceRegistryPropertyW(devInfoSet, ref devInfo, property, out _, buffer, required, out _))
        {
            return null;
        }

        return System.Text.Encoding.Unicode.GetString(buffer).TrimEnd('\0');
    }

    private static unsafe string? TryGetSourceDeviceName(Luid adapterId, uint sourceId)
    {
        var info = new DisplayConfigSourceDeviceName
        {
            Header = new DisplayConfigDeviceInfoHeader
            {
                Type = DisplayConfigDeviceInfoGetSourceName,
                Size = (uint)sizeof(DisplayConfigSourceDeviceName),
                AdapterId = adapterId,
                Id = sourceId
            }
        };

        return DisplayConfigGetDeviceInfo(ref info.Header) == 0
            ? ExtractFixedUtf16(info.ViewGdiDeviceName, 32)
            : null;
    }

    private static unsafe string? TryGetTargetFriendlyName(Luid adapterId, uint targetId)
    {
        var info = new DisplayConfigTargetDeviceName
        {
            Header = new DisplayConfigDeviceInfoHeader
            {
                Type = DisplayConfigDeviceInfoGetTargetName,
                Size = (uint)sizeof(DisplayConfigTargetDeviceName),
                AdapterId = adapterId,
                Id = targetId
            }
        };

        return DisplayConfigGetDeviceInfo(ref info.Header) == 0
            ? ExtractFixedUtf16(info.MonitorFriendlyDeviceName, 64)
            : null;
    }

    private static unsafe bool TryGetHdrEnabled(Luid adapterId, uint targetId)
    {
        var info = new DisplayConfigGetAdvancedColorInfo
        {
            Header = new DisplayConfigDeviceInfoHeader
            {
                Type = DisplayConfigDeviceInfoGetAdvancedColorInfo,
                Size = (uint)sizeof(DisplayConfigGetAdvancedColorInfo),
                AdapterId = adapterId,
                Id = targetId
            }
        };

        if (DisplayConfigGetDeviceInfo(ref info.Header) != 0)
        {
            return false;
        }

        // Bit 1 of DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO::value is advancedColorEnabled.
        return (info.Value & 0x2) != 0;
    }

    private static unsafe (int? Min, int? Cur, int? Max) TryGetRelativeDpiScale(Luid adapterId, uint sourceId)
    {
        var info = new DisplayConfigSourceDpiScaleGet
        {
            Header = new DisplayConfigDeviceInfoHeader
            {
                Type = DisplayConfigDeviceInfoGetDpiScale,
                Size = (uint)sizeof(DisplayConfigSourceDpiScaleGet),
                AdapterId = adapterId,
                Id = sourceId
            }
        };

        if (DisplayConfigGetDeviceInfo(ref info.Header) != 0)
        {
            return (null, null, null);
        }

        return (info.MinScaleRel, info.CurScaleRel, info.MaxScaleRel);
    }

    private static unsafe void EnumerateAudioFlow(
        IntPtr enumeratorPtr,
        int dataFlow,
        bool isCapture,
        List<RawAudioEndpointSnapshot> results)
    {
        IntPtr* enumVtbl = *(IntPtr**)enumeratorPtr;

        string? defaultId = null;
        var getDefault = (delegate* unmanaged[Stdcall]<IntPtr, int, int, out IntPtr, int>)enumVtbl[4];
        if (getDefault(enumeratorPtr, dataFlow, EConsole, out IntPtr defaultDevicePtr) >= 0 && defaultDevicePtr != IntPtr.Zero)
        {
            try
            {
                defaultId = TryGetAudioDeviceId(defaultDevicePtr);
            }
            finally
            {
                ComRelease(defaultDevicePtr);
            }
        }

        var enumEndpoints = (delegate* unmanaged[Stdcall]<IntPtr, int, uint, out IntPtr, int>)enumVtbl[3];
        if (enumEndpoints(enumeratorPtr, dataFlow, DeviceStateActive, out IntPtr collectionPtr) < 0 || collectionPtr == IntPtr.Zero)
        {
            return;
        }

        try
        {
            IntPtr* colVtbl = *(IntPtr**)collectionPtr;
            var getCount = (delegate* unmanaged[Stdcall]<IntPtr, out uint, int>)colVtbl[3];
            var getItem = (delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)colVtbl[4];
            if (getCount(collectionPtr, out uint count) < 0)
            {
                return;
            }

            for (uint i = 0; i < count; i++)
            {
                if (getItem(collectionPtr, i, out IntPtr devicePtr) < 0 || devicePtr == IntPtr.Zero)
                {
                    continue;
                }

                try
                {
                    string? id = TryGetAudioDeviceId(devicePtr);
                    if (string.IsNullOrWhiteSpace(id))
                    {
                        continue;
                    }

                    string? friendly = TryGetAudioDeviceFriendlyName(devicePtr);
                    bool isDefault = defaultId is not null && string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase);
                    results.Add(new RawAudioEndpointSnapshot(id, friendly, isCapture, isDefault));
                }
                finally
                {
                    ComRelease(devicePtr);
                }
            }
        }
        finally
        {
            ComRelease(collectionPtr);
        }
    }

    private static unsafe string? TryGetAudioDeviceId(IntPtr devicePtr)
    {
        IntPtr* vtbl = *(IntPtr**)devicePtr;
        var getId = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)vtbl[5];
        if (getId(devicePtr, out IntPtr idPtr) < 0 || idPtr == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUni(idPtr);
        }
        finally
        {
            CoTaskMemFree(idPtr);
        }
    }

    private static unsafe string? TryGetAudioDeviceFriendlyName(IntPtr devicePtr)
    {
        IntPtr* devVtbl = *(IntPtr**)devicePtr;
        var openStore = (delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)devVtbl[4];
        if (openStore(devicePtr, StgmRead, out IntPtr storePtr) < 0 || storePtr == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            IntPtr* storeVtbl = *(IntPtr**)storePtr;
            var getValue = (delegate* unmanaged[Stdcall]<IntPtr, ref PropertyKey, out PropVariant, int>)storeVtbl[5];
            var key = PkeyDeviceFriendlyName;
            if (getValue(storePtr, ref key, out var pv) < 0)
            {
                return null;
            }

            try
            {
                return pv.Vt == VtLpwstr && pv.Data1 != IntPtr.Zero
                    ? Marshal.PtrToStringUni(pv.Data1)
                    : null;
            }
            finally
            {
                _ = PropVariantClear(ref pv);
            }
        }
        finally
        {
            ComRelease(storePtr);
        }
    }

    private static string? TryRenderEventXml(IntPtr eventHandle)
    {
        _ = EvtRender(IntPtr.Zero, eventHandle, EvtRenderEventXml, 0, IntPtr.Zero, out uint bufferUsed, out _);
        if (bufferUsed == 0)
        {
            return null;
        }

        IntPtr buffer = Marshal.AllocHGlobal(checked((int)bufferUsed));
        try
        {
            if (!EvtRender(IntPtr.Zero, eventHandle, EvtRenderEventXml, bufferUsed, buffer, out _, out _))
            {
                return null;
            }

            return Marshal.PtrToStringUni(buffer);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static unsafe void ComRelease(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero)
        {
            return;
        }

        IntPtr* vtbl = *(IntPtr**)ptr;
        var release = (delegate* unmanaged[Stdcall]<IntPtr, uint>)vtbl[2];
        _ = release(ptr);
    }

    private static unsafe string ExtractFixedUtf16(char* chars, int maxLength)
    {
        int len = 0;
        while (len < maxLength && chars[len] != '\0')
        {
            len++;
        }

        return new string(chars, 0, len);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct DxgiAdapterDesc1
    {
        public fixed char Description[128];
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public Luid AdapterLuid;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDevinfoData
    {
        public uint CbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public nuint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigRational
    {
        public uint Numerator;
        public uint Denominator;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathSourceInfo
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathTargetInfo
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint OutputTechnology;
        public uint Rotation;
        public uint Scaling;
        public DisplayConfigRational RefreshRate;
        public uint ScanLineOrdering;
        public int TargetAvailable;
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathInfo
    {
        public DisplayConfigPathSourceInfo SourceInfo;
        public DisplayConfigPathTargetInfo TargetInfo;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigModeInfo
    {
        public uint InfoType;
        public uint Id;
        public Luid AdapterId;
        public uint Data0;
        public uint Data1;
        public uint Data2;
        public uint Data3;
        public uint Data4;
        public uint Data5;
        public uint Data6;
        public uint Data7;
        public uint Data8;
        public uint Data9;
        public uint Data10;
        public uint Data11;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigDeviceInfoHeader
    {
        public int Type;
        public uint Size;
        public Luid AdapterId;
        public uint Id;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct DisplayConfigSourceDeviceName
    {
        public DisplayConfigDeviceInfoHeader Header;
        public fixed char ViewGdiDeviceName[32];
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct DisplayConfigTargetDeviceName
    {
        public DisplayConfigDeviceInfoHeader Header;
        public uint Flags;
        public uint OutputTechnology;
        public ushort EdidManufactureId;
        public ushort EdidProductCodeId;
        public uint ConnectorInstance;
        public fixed char MonitorFriendlyDeviceName[64];
        public fixed char MonitorDevicePath[128];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigGetAdvancedColorInfo
    {
        public DisplayConfigDeviceInfoHeader Header;
        public uint Value;
        public int ColorEncoding;
        public uint BitsPerColorChannel;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigSourceDpiScaleGet
    {
        public DisplayConfigDeviceInfoHeader Header;
        public int MinScaleRel;
        public int CurScaleRel;
        public int MaxScaleRel;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct PropertyKey(Guid fmtid, uint pid)
    {
        public readonly Guid Fmtid = fmtid;
        public readonly uint Pid = pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort Vt;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public IntPtr Data1;
        public IntPtr Data2;
    }

    [LibraryImport("dxgi.dll")]
    private static partial int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);

    [LibraryImport("setupapi.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr SetupDiGetClassDevsW(
        ref Guid classGuid,
        string? enumerator,
        IntPtr hwndParent,
        uint flags);

    [LibraryImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupDiEnumDeviceInfo(
        IntPtr deviceInfoSet,
        uint memberIndex,
        ref SpDevinfoData deviceInfoData);

    [LibraryImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupDiGetDeviceRegistryPropertyW(
        IntPtr deviceInfoSet,
        ref SpDevinfoData deviceInfoData,
        uint property,
        out uint propertyRegDataType,
        [Out] byte[]? propertyBuffer,
        uint propertyBufferSize,
        out uint requiredSize);

    [LibraryImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [LibraryImport("user32.dll")]
    private static partial int GetDisplayConfigBufferSizes(
        uint flags,
        out uint numPathArrayElements,
        out uint numModeInfoArrayElements);

    [LibraryImport("user32.dll")]
    private static partial int QueryDisplayConfig(
        uint flags,
        ref uint numPathArrayElements,
        [Out] DisplayConfigPathInfo[] pathArray,
        ref uint numModeInfoArrayElements,
        [Out] DisplayConfigModeInfo[] modeInfoArray,
        IntPtr currentTopologyId);

    [LibraryImport("user32.dll")]
    private static partial int DisplayConfigGetDeviceInfo(ref DisplayConfigDeviceInfoHeader requestPacket);

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(
        ref Guid rclsid,
        IntPtr pUnkOuter,
        uint dwClsContext,
        ref Guid riid,
        out IntPtr ppv);

    [LibraryImport("ole32.dll")]
    private static partial void CoTaskMemFree(IntPtr pv);

    [LibraryImport("ole32.dll")]
    private static partial int PropVariantClear(ref PropVariant pvar);

    [LibraryImport("wevtapi.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr EvtQuery(
        IntPtr session,
        string path,
        string query,
        uint flags);

    [LibraryImport("wevtapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EvtNext(
        IntPtr resultSet,
        uint eventArraySize,
        [Out] IntPtr[] eventArray,
        uint timeout,
        uint flags,
        out uint returned);

    [LibraryImport("wevtapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EvtRender(
        IntPtr context,
        IntPtr fragment,
        int flags,
        uint bufferSize,
        IntPtr buffer,
        out uint bufferUsed,
        out uint propertyCount);

    [LibraryImport("wevtapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EvtClose(IntPtr handle);
}
