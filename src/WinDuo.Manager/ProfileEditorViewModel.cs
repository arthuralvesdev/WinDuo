using WinDuo.Core.Domain;
using WinDuo.Core.Ipc;
using WinDuo.Core.Services;

namespace WinDuo.Manager;

public sealed record GpuOptionViewModel(
    string? AdapterLuid,
    string? AdapterName,
    string DisplayLabel,
    bool SupportsHardwareEncoding,
    bool IsIntegrated,
    bool Recommended);

public sealed record ProfileValidationResult(
    bool IsValid,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Pure helper for CPU affinity bitmask editing and multi-seat core partitioning (#13).
/// </summary>
public static class CpuAffinityHelper
{
    public const int MaxSupportedLogicalProcessors = 63;

    public static long BuildMask(IEnumerable<int> coreIndices, int logicalProcessorCount)
    {
        ArgumentNullException.ThrowIfNull(coreIndices);
        if (logicalProcessorCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(logicalProcessorCount), "Logical processor count must be positive.");
        }

        int capped = Math.Min(logicalProcessorCount, MaxSupportedLogicalProcessors);
        long mask = 0;

        foreach (int core in coreIndices)
        {
            if (core < 0 || core >= capped)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(coreIndices),
                    $"Core index {core} is outside valid range 0..{capped - 1}.");
            }

            mask |= 1L << core;
        }

        return mask;
    }

    public static IReadOnlyList<int> ParseMask(long mask, int logicalProcessorCount)
    {
        if (logicalProcessorCount <= 0 || mask <= 0)
        {
            return [];
        }

        int capped = Math.Min(logicalProcessorCount, MaxSupportedLogicalProcessors);
        var cores = new List<int>();
        for (int i = 0; i < capped; i++)
        {
            if ((mask & (1L << i)) != 0)
            {
                cores.Add(i);
            }
        }

        return cores;
    }

    /// <summary>
    /// Recommends non-overlapping CPU affinity masks for <paramref name="seatCount"/> isolated seats,
    /// reserving the first share of cores for the primary Windows console desktop.
    /// </summary>
    public static IReadOnlyList<CpuAffinitySpec> RecommendSplitMasks(int logicalProcessorCount, int seatCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(logicalProcessorCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(seatCount);

        int capped = Math.Min(logicalProcessorCount, MaxSupportedLogicalProcessors);
        int totalPartitions = seatCount + 1; // partition 0 reserved for host console
        int coresPerPartition = capped / totalPartitions;
        if (coresPerPartition <= 0)
        {
            return Enumerable.Repeat(new CpuAffinitySpec(Enabled: false, ProcessorMask: 0), seatCount).ToList();
        }

        var result = new List<CpuAffinitySpec>(seatCount);
        for (int seat = 0; seat < seatCount; seat++)
        {
            int start = (seat + 1) * coresPerPartition;
            int end = seat == seatCount - 1 ? capped : start + coresPerPartition;
            long mask = BuildMask(Enumerable.Range(start, end - start), capped);
            result.Add(new CpuAffinitySpec(Enabled: true, ProcessorMask: mask));
        }

        return result;
    }
}

/// <summary>
/// Pure helper for building GPU selection choices from probed host GPUs (#13).
/// </summary>
public static class GpuSelectionHelper
{
    public static IReadOnlyList<GpuOptionViewModel> BuildOptions(IReadOnlyList<GpuAdapterInfo>? adapters)
    {
        var options = new List<GpuOptionViewModel>
        {
            new(
                AdapterLuid: null,
                AdapterName: null,
                DisplayLabel: "Auto (let Sunshine pick primary hardware encoder)",
                SupportsHardwareEncoding: true,
                IsIntegrated: false,
                Recommended: false)
        };

        if (adapters is null)
        {
            return options;
        }

        foreach (var gpu in adapters)
        {
            bool recommended = !gpu.IsIntegrated && gpu.SupportsHardwareEncoding;
            string kind = gpu.IsIntegrated ? "iGPU" : "dGPU";
            string enc = gpu.SupportsHardwareEncoding ? "HW Enc" : "No HW Enc";
            options.Add(new GpuOptionViewModel(
                AdapterLuid: gpu.Luid,
                AdapterName: gpu.Name,
                DisplayLabel: $"{gpu.Name} ({kind}, {gpu.DedicatedVideoMemoryMb} MB, {enc})",
                SupportsHardwareEncoding: gpu.SupportsHardwareEncoding,
                IsIntegrated: gpu.IsIntegrated,
                Recommended: recommended));
        }

        return options;
    }

    public static GpuSelection CreateSelection(GpuOptionViewModel? option, bool requireHardwareEncoder = true)
    {
        if (option is null || string.IsNullOrWhiteSpace(option.AdapterLuid))
        {
            return new GpuSelection(null, null, requireHardwareEncoder);
        }

        return new GpuSelection(option.AdapterLuid, option.AdapterName, requireHardwareEncoder);
    }
}

/// <summary>
/// UI-agnostic editor ViewModel for client profiles, CPU affinity, and GPU selection (#13).
/// Never runs session orchestration; delegates destructive profile removal through
/// <see cref="IWinDuoServiceClient"/> so active-session protection is always enforced.
/// </summary>
public sealed class ProfileEditorViewModel
{
    public string Name { get; set; } = "winduo-seat1";
    public int Width { get; set; } = DisplayProfile.PoCBaseline.Width;
    public int Height { get; set; } = DisplayProfile.PoCBaseline.Height;
    public int RefreshRateHz { get; set; } = DisplayProfile.PoCBaseline.RefreshRateHz;
    public int DpiScalePercent { get; set; } = DisplayProfile.PoCBaseline.DpiScalePercent;
    public ColorMode ColorMode { get; set; } = ColorMode.Sdr;
    public bool NormalizeDpiOnStart { get; set; } = true;
    public bool EnableControllerIsolation { get; set; } = true;
    public string VirtualControllerProfile { get; set; } = "x360";
    public bool AllowIsolatedSteam { get; set; } = true;
    public string? PreferredAdapterLuid { get; set; }
    public string? PreferredAdapterName { get; set; }
    public bool RequireDedicatedHardwareEncoder { get; set; } = true;
    public bool CpuAffinityEnabled { get; set; }
    public long CpuAffinityMask { get; set; }

    public void LoadFrom(SessionProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        Name = profile.Name;
        Width = profile.Display.Width;
        Height = profile.Display.Height;
        RefreshRateHz = profile.Display.RefreshRateHz;
        DpiScalePercent = profile.Display.DpiScalePercent;
        ColorMode = profile.Display.ColorMode;
        NormalizeDpiOnStart = profile.NormalizeDpiOnStart;
        EnableControllerIsolation = profile.EnableControllerIsolation;
        VirtualControllerProfile = profile.VirtualControllerProfile;
        AllowIsolatedSteam = profile.AllowIsolatedSteam;
        PreferredAdapterLuid = profile.Gpu.PreferredAdapterLuid;
        PreferredAdapterName = profile.Gpu.PreferredAdapterName;
        RequireDedicatedHardwareEncoder = profile.Gpu.RequireDedicatedHardwareEncoder;
        CpuAffinityEnabled = profile.CpuAffinity.Enabled;
        CpuAffinityMask = profile.CpuAffinity.ProcessorMask;
    }

    public void ApplyGpuOption(GpuOptionViewModel option)
    {
        ArgumentNullException.ThrowIfNull(option);
        var sel = GpuSelectionHelper.CreateSelection(option, RequireDedicatedHardwareEncoder);
        PreferredAdapterLuid = sel.PreferredAdapterLuid;
        PreferredAdapterName = sel.PreferredAdapterName;
    }

    public void ApplyCpuCores(IEnumerable<int> cores, int logicalProcessorCount)
    {
        long mask = CpuAffinityHelper.BuildMask(cores, logicalProcessorCount);
        CpuAffinityEnabled = mask > 0;
        CpuAffinityMask = mask;
    }

    public ProfileValidationResult Validate(int logicalProcessorCount = 16)
    {
        var errors = new List<string>();
        var warnings = new List<string>();

        if (!InstanceName.TryParse(Name, out _, out string nameError))
        {
            errors.Add(nameError);
        }

        if (Width < 640 || Height < 480)
        {
            errors.Add($"Resolution {Width}x{Height} is below minimum 640x480.");
        }

        if (RefreshRateHz is < 30 or > 240)
        {
            errors.Add($"Refresh rate {RefreshRateHz} Hz is outside supported range 30..240 Hz.");
        }

        if (CpuAffinityEnabled && CpuAffinityMask <= 0)
        {
            errors.Add("CPU affinity is enabled but no logical cores are selected.");
        }
        else if (CpuAffinityEnabled)
        {
            int capped = Math.Min(logicalProcessorCount, CpuAffinityHelper.MaxSupportedLogicalProcessors);
            long validBits = capped >= 63 ? long.MaxValue : (1L << capped) - 1;
            if ((CpuAffinityMask & ~validBits) != 0)
            {
                errors.Add($"CPU affinity mask 0x{CpuAffinityMask:X} references cores beyond host capacity ({logicalProcessorCount}).");
            }
        }

        if (DpiScalePercent >= 150 && !NormalizeDpiOnStart)
        {
            warnings.Add($"DPI {DpiScalePercent}% with NormalizeDpiOnStart disabled risks black-screen capture (#154).");
        }

        if (ColorMode != ColorMode.Sdr)
        {
            warnings.Add("HDR is experimental; SDR 1080p60 is the validated PoC baseline.");
        }

        return new ProfileValidationResult(errors.Count == 0, errors, warnings);
    }

    public SessionProfile BuildProfile()
    {
        var instance = InstanceName.Parse(Name);
        return new SessionProfile(
            Name: instance.Value,
            WindowsAccountName: instance.Value,
            Display: new DisplayProfile(Width, Height, RefreshRateHz, DpiScalePercent, ColorMode),
            Audio: new AudioProfile(),
            Gpu: new GpuSelection(PreferredAdapterLuid, PreferredAdapterName, RequireDedicatedHardwareEncoder),
            CpuAffinity: new CpuAffinitySpec(CpuAffinityEnabled, CpuAffinityEnabled ? CpuAffinityMask : 0),
            EnableControllerIsolation: EnableControllerIsolation,
            VirtualControllerProfile: ControllerOwnershipManager.NormalizeProfileName(VirtualControllerProfile),
            EnforceSdrBaseline: ColorMode == ColorMode.Sdr,
            NormalizeDpiOnStart: NormalizeDpiOnStart,
            AllowIsolatedSteam: AllowIsolatedSteam);
    }

    public static Task<bool> RemoveProfileViaServiceAsync(
        IWinDuoServiceClient serviceClient,
        string instanceName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(serviceClient);
        var instance = InstanceName.Parse(instanceName);
        return serviceClient.RemoveProfileAsync(instance, cancellationToken);
    }
}
