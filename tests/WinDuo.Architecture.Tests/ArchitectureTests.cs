using System.Reflection;
using System.Runtime.Versioning;
using WinDuo.Cli;
using WinDuo.Core.Domain;
using WinDuo.Diagnostics;
using WinDuo.Integrations.Sunshine;
using WinDuo.Manager;
using WinDuo.Service;
using WinDuo.Windows;
using Xunit;

namespace WinDuo.Architecture.Tests;

public sealed class ArchitectureBoundaryTests
{
    [Fact]
    public void WinDuoCore_ReferencesNoOtherWinDuoAssemblies()
    {
        var refs = typeof(InstanceName).Assembly.GetReferencedAssemblies()
            .Select(a => a.Name)
            .Where(n => n is not null && n.StartsWith("WinDuo.", StringComparison.Ordinal))
            .ToList();

        Assert.Empty(refs);
    }

    [Fact]
    public void CrossPlatformLibraries_DoNotReferenceWinDuoWindowsOrTestDoubles()
    {
        Assembly[] crossPlatform =
        [
            typeof(InstanceName).Assembly,
            typeof(DoctorEngine).Assembly,
            typeof(SunshineAdapter).Assembly,
            typeof(TrayManagerViewModel).Assembly
        ];

        foreach (var asm in crossPlatform)
        {
            var refs = asm.GetReferencedAssemblies().Select(a => a.Name).ToList();
            Assert.DoesNotContain("WinDuo.Windows", refs);
            Assert.DoesNotContain("WinDuo.TestDoubles", refs);
        }
    }

    [Fact]
    public void ProductionAssemblies_NeverReferenceTestDoubles()
    {
        Assembly[] production =
        [
            typeof(InstanceName).Assembly,
            typeof(DoctorEngine).Assembly,
            typeof(SunshineAdapter).Assembly,
            typeof(WindowsSessionPlatform).Assembly,
            typeof(WinDuoWorker).Assembly,
            typeof(CliApplication).Assembly,
            typeof(TrayManagerViewModel).Assembly
        ];

        foreach (var asm in production)
        {
            var refs = asm.GetReferencedAssemblies().Select(a => a.Name).ToList();
            Assert.DoesNotContain("WinDuo.TestDoubles", refs);
        }
    }

    [Fact]
    public void WinDuoManager_ReferencesOnlyWinDuoCore()
    {
        var refs = typeof(TrayManagerViewModel).Assembly.GetReferencedAssemblies()
            .Select(a => a.Name)
            .Where(n => n is not null && n.StartsWith("WinDuo.", StringComparison.Ordinal))
            .ToList();

        Assert.Equal(["WinDuo.Core"], refs);
    }

    [Fact]
    public void WinDuoWindows_AllPublicTypesAreMarkedSupportedOSPlatformWindows()
    {
        var publicTypes = typeof(WindowsSessionPlatform).Assembly.GetExportedTypes();
        Assert.NotEmpty(publicTypes);

        foreach (var type in publicTypes)
        {
            var attrs = type.GetCustomAttributes<SupportedOSPlatformAttribute>(inherit: false);
            Assert.Contains(attrs, a => string.Equals(a.PlatformName, "windows", StringComparison.OrdinalIgnoreCase));
        }
    }
}
