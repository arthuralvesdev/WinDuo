using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;
using WinDuo.Core.Services;

namespace WinDuo.Integrations.Steam;

public enum SteamLibraryAccessMode
{
    /// <summary>Each <c>winduo-*</c> instance owns a dedicated writable Steam library directory.</summary>
    DedicatedPerInstance = 0,

    /// <summary>
    /// Instances share a read-only game library path while keeping userdata, config, shader cache,
    /// AppData, and Temp strictly isolated per user/session.
    /// </summary>
    SharedReadOnly = 1
}

public sealed record IsolatedSteamLaunchOptions(
    string SteamExecutablePath,
    string BaseDataDirectory,
    SteamLibraryAccessMode LibraryMode = SteamLibraryAccessMode.DedicatedPerInstance,
    string? SharedLibraryPath = null,
    bool StartBigPicture = false,
    IReadOnlyList<string>? ExtraArguments = null);

public sealed record IsolatedSteamPlan(
    string InstanceName,
    string WindowsAccountName,
    int WindowsSessionId,
    IsolatedProfileLayout ProfileLayout,
    string SteamUserDataDirectory,
    string SteamConfigDirectory,
    string SteamShaderCacheDirectory,
    string EffectiveLibraryDirectory,
    SteamLibraryAccessMode LibraryMode,
    bool SharedLibraryReadOnly,
    ManagedProcessSpec ProcessSpec,
    IReadOnlyList<string> Advisories);

public sealed record SteamIsolationValidationResult(
    bool IsIsolated,
    IReadOnlyList<string> Conflicts);

/// <summary>
/// Plans isolated Steam launches per <c>winduo-*</c> user and Windows session (#8).
/// Isolates user profile, Steam userdata/config/shader-cache, temp directories, and process
/// boundaries; supports either dedicated per-instance libraries or shared read-only libraries;
/// keeps AntiCheatGuard strictly informational and never bypasses DRM or anti-cheat.
/// </summary>
public static class IsolatedSteamPlanner
{
    public const string InformationalAntiCheatNotice =
        "AntiCheatGuard (informational only): WinDuo never bypasses Steam DRM, VAC, or kernel anti-cheat. Run protected titles on the primary console session.";

    public static IsolatedSteamPlan BuildLaunchPlan(
        InstanceName instance,
        SessionProfile profile,
        int windowsSessionId,
        IsolatedSteamLaunchOptions options,
        IReadOnlyList<AntiCheatComponentInfo>? detectedAntiCheat = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(options);

        if (!profile.AllowIsolatedSteam)
        {
            throw new InvalidOperationException(
                $"Profile '{profile.Name}' has AllowIsolatedSteam disabled; refusing to plan isolated Steam launch.");
        }

        if (windowsSessionId <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(windowsSessionId),
                "Isolated Steam must target an interactive Windows session (> 0).");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(options.SteamExecutablePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.BaseDataDirectory);

        var layout = ProfileLayoutBuilder.Build(instance, profile, options.BaseDataDirectory);
        string userDataDir = Path.Combine(layout.SteamDataDirectory, "userdata");
        string configDir = Path.Combine(layout.SteamDataDirectory, "config");
        string shaderCacheDir = Path.Combine(layout.SteamDataDirectory, "shadercache");
        string dedicatedLibraryDir = Path.Combine(layout.SteamDataDirectory, "library");

        string effectiveLibraryDir;
        bool sharedReadOnly;
        var advisories = new List<string> { InformationalAntiCheatNotice };

        if (options.LibraryMode == SteamLibraryAccessMode.SharedReadOnly)
        {
            if (string.IsNullOrWhiteSpace(options.SharedLibraryPath))
            {
                throw new ArgumentException(
                    "SharedLibraryPath is required when LibraryMode is SharedReadOnly.",
                    nameof(options));
            }

            effectiveLibraryDir = Path.GetFullPath(options.SharedLibraryPath);
            if (PathsOverlap(effectiveLibraryDir, layout.SteamDataDirectory))
            {
                throw new ArgumentException(
                    $"Shared read-only library '{effectiveLibraryDir}' must not overlap per-instance writable Steam data '{layout.SteamDataDirectory}'.",
                    nameof(options));
            }

            sharedReadOnly = true;
            advisories.Add(
                $"Shared library '{effectiveLibraryDir}' is configured read-only; disable simultaneous game patching across seats to avoid manifest lock conflicts.");
        }
        else
        {
            effectiveLibraryDir = dedicatedLibraryDir;
            sharedReadOnly = false;
        }

        if (detectedAntiCheat is not null)
        {
            foreach (var ac in detectedAntiCheat.Where(c => c.Detected))
            {
                advisories.Add(
                    $"AntiCheatGuard advisory: detected '{ac.Name}' ({ac.ServiceOrDriverName}). {ac.AdvisoryNote}");
            }
        }

        var args = new List<string>
        {
            "-silent"
        };

        if (options.StartBigPicture)
        {
            args.Add("-tenfoot");
        }

        if (options.ExtraArguments is not null)
        {
            foreach (string extra in options.ExtraArguments)
            {
                if (string.IsNullOrWhiteSpace(extra))
                {
                    continue;
                }

                if (extra.Contains('\n', StringComparison.Ordinal) || extra.Contains('\r', StringComparison.Ordinal))
                {
                    throw new ArgumentException($"Invalid newline in Steam argument '{extra}'.", nameof(options));
                }

                args.Add(extra);
            }
        }

        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["WINDUO_INSTANCE"] = instance.Value,
            ["WINDUO_STEAM_USERDATA"] = userDataDir,
            ["WINDUO_STEAM_CONFIG"] = configDir,
            ["WINDUO_STEAM_SHADERCACHE"] = shaderCacheDir,
            ["WINDUO_STEAM_LIBRARY"] = effectiveLibraryDir,
            ["WINDUO_STEAM_LIBRARY_READONLY"] = sharedReadOnly ? "1" : "0",
            ["APPDATA"] = layout.AppDataDirectory,
            ["LOCALAPPDATA"] = Path.Combine(layout.AppDataDirectory, "Local"),
            ["TEMP"] = layout.TempDirectory,
            ["TMP"] = layout.TempDirectory
        };

        long? affinity = profile.CpuAffinity.Enabled && profile.CpuAffinity.ProcessorMask > 0
            ? profile.CpuAffinity.ProcessorMask
            : null;

        var spec = new ManagedProcessSpec(
            ExecutablePath: options.SteamExecutablePath,
            Arguments: args,
            WorkingDirectory: Path.GetDirectoryName(options.SteamExecutablePath),
            EnvironmentVariables: env,
            TargetWindowsSessionId: windowsSessionId,
            RunHidden: false,
            ProcessorAffinityMask: affinity);

        return new IsolatedSteamPlan(
            InstanceName: instance.Value,
            WindowsAccountName: profile.WindowsAccountName,
            WindowsSessionId: windowsSessionId,
            ProfileLayout: layout,
            SteamUserDataDirectory: userDataDir,
            SteamConfigDirectory: configDir,
            SteamShaderCacheDirectory: shaderCacheDir,
            EffectiveLibraryDirectory: effectiveLibraryDir,
            LibraryMode: options.LibraryMode,
            SharedLibraryReadOnly: sharedReadOnly,
            ProcessSpec: spec,
            Advisories: advisories);
    }

    /// <summary>
    /// Verifies that two concurrent Steam launch plans are properly isolated across users,
    /// Windows sessions, and writable directories.
    /// </summary>
    public static SteamIsolationValidationResult ValidateConcurrentPlans(
        IsolatedSteamPlan planA,
        IsolatedSteamPlan planB)
    {
        ArgumentNullException.ThrowIfNull(planA);
        ArgumentNullException.ThrowIfNull(planB);

        var conflicts = new List<string>();

        if (string.Equals(planA.InstanceName, planB.InstanceName, StringComparison.OrdinalIgnoreCase))
        {
            conflicts.Add($"Both plans target the same instance '{planA.InstanceName}'.");
        }

        if (string.Equals(planA.WindowsAccountName, planB.WindowsAccountName, StringComparison.OrdinalIgnoreCase))
        {
            conflicts.Add($"Both plans use the same Windows account '{planA.WindowsAccountName}'; separate winduo-* accounts are required.");
        }

        if (planA.WindowsSessionId == planB.WindowsSessionId)
        {
            conflicts.Add($"Both plans target the same Windows session ID {planA.WindowsSessionId}.");
        }

        if (PathsOverlap(planA.SteamUserDataDirectory, planB.SteamUserDataDirectory))
        {
            conflicts.Add("Steam userdata directories overlap between instances.");
        }

        if (PathsOverlap(planA.SteamConfigDirectory, planB.SteamConfigDirectory))
        {
            conflicts.Add("Steam config directories overlap between instances.");
        }

        if (PathsOverlap(planA.ProfileLayout.TempDirectory, planB.ProfileLayout.TempDirectory))
        {
            conflicts.Add("Temp directories overlap between instances.");
        }

        if (PathsOverlap(planA.EffectiveLibraryDirectory, planB.EffectiveLibraryDirectory) &&
            (!planA.SharedLibraryReadOnly || !planB.SharedLibraryReadOnly))
        {
            conflicts.Add("Steam library directories overlap without both instances configured as SharedReadOnly.");
        }

        return new SteamIsolationValidationResult(conflicts.Count == 0, conflicts);
    }

    private static bool PathsOverlap(string pathA, string pathB)
    {
        string fullA = NormalizeDir(pathA);
        string fullB = NormalizeDir(pathB);
        return fullA.StartsWith(fullB, StringComparison.OrdinalIgnoreCase) ||
               fullB.StartsWith(fullA, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeDir(string path)
    {
        string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return full + Path.DirectorySeparatorChar;
    }
}
