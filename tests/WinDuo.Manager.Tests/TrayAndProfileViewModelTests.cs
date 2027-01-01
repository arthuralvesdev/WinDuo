using WinDuo.Core.Domain;
using WinDuo.Core.Ipc;
using WinDuo.Core.Services;
using WinDuo.Manager;
using WinDuo.TestDoubles;
using Xunit;

namespace WinDuo.Manager.Tests;

/// <summary>
/// Unit and named-pipe integration tests for #13 (WinDuo.Manager tray ViewModel,
/// client profile editor, CPU affinity partitioning, and GPU selection).
/// </summary>
public sealed class TrayAndProfileViewModelTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "winduo-mgr-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public async Task TrayManagerViewModel_OverRealNamedPipe_ListsStartsStopsAndLoadsLogs()
    {
        string pipeName = $"winduo-mgr-test-{Guid.NewGuid():N}";
        var store = new JsonConfigurationStore(Path.Combine(_dir, "winduo.json"));
        var journal = new SessionEventJournal();
        var orchestrator = new SessionOrchestrator(
            new PortAllocator(),
            new FakeSessionPlatform(),
            new FakeProcessRunner(),
            new FakeRdpAdapter(),
            new FakeStreamingHost(),
            new FakeCredentialStore(),
            new OrchestratorOptions("wfreerdp.exe", Path.Combine(_dir, "sunshine"), TimeSpan.FromSeconds(1)),
            journal,
            new ManualTimeProvider());
        var manager = new InstanceManager(store, orchestrator, journal);
        var server = new WinDuoIpcServer(manager, new CrossPlatformPipeServerFactory(), new WinDuoIpcServerOptions(pipeName));

        using var cts = new CancellationTokenSource();
        Task serverTask = server.RunAsync(cts.Token);

        try
        {
            var client = ManagerPipeClientFactory.Create(pipeName);
            var vm = new TrayManagerViewModel(client);

            await vm.RefreshAsync();
            Assert.True(vm.IsServiceReachable);
            Assert.Equal(TrayHealthIndicator.Idle, vm.Indicator);
            var seat = Assert.Single(vm.Instances);
            Assert.Equal("winduo-seat1", seat.InstanceName);
            Assert.True(seat.CanStart);
            Assert.False(seat.CanStop);

            // Start over named pipe
            Assert.True(await vm.StartInstanceAsync("winduo-seat1"));
            Assert.Equal(TrayHealthIndicator.Running, vm.Indicator);
            var running = Assert.Single(vm.Instances);
            Assert.Equal(SessionState.Running, running.State);
            Assert.False(running.CanStart);
            Assert.True(running.CanStop);
            Assert.NotNull(running.WindowsSessionId);

            // Logs over named pipe
            var logs = await vm.LoadRecentLogsAsync("winduo-seat1", last: 10);
            Assert.NotEmpty(logs.Events);

            // Stop over named pipe
            Assert.True(await vm.StopInstanceAsync("winduo-seat1"));
            Assert.Equal(TrayHealthIndicator.Idle, vm.Indicator);
            Assert.Equal(SessionState.Stopped, Assert.Single(vm.Instances).State);
        }
        finally
        {
            await cts.CancelAsync();
            try
            {
                await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    [Fact]
    public async Task TrayManagerViewModel_WhenServiceStopped_ReportsServiceOfflineCleanly()
    {
        var client = ManagerPipeClientFactory.Create($"winduo-absent-{Guid.NewGuid():N}");
        var vm = new TrayManagerViewModel(client);

        await vm.RefreshAsync();

        Assert.False(vm.IsServiceReachable);
        Assert.Equal(TrayHealthIndicator.ServiceOffline, vm.Indicator);
        Assert.Contains("stopped", vm.StatusBanner, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(vm.LastError);
    }

    [Fact]
    public async Task TrayManagerViewModel_WhenInvalidInstanceName_RejectsBeforeCallingService()
    {
        var client = ManagerPipeClientFactory.Create($"winduo-unused-{Guid.NewGuid():N}");
        var vm = new TrayManagerViewModel(client);

        bool ok = await vm.StartInstanceAsync("Administrator");

        Assert.False(ok);
        Assert.NotNull(vm.LastError);
        Assert.Contains("winduo-", vm.LastError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CpuAffinityHelper_BuildsParsesAndRecommendsNonOverlappingSeatMasks()
    {
        long mask = CpuAffinityHelper.BuildMask([4, 5, 6, 7], logicalProcessorCount: 16);
        Assert.Equal(0xF0L, mask);
        Assert.Equal([4, 5, 6, 7], CpuAffinityHelper.ParseMask(mask, logicalProcessorCount: 16));

        var split = CpuAffinityHelper.RecommendSplitMasks(logicalProcessorCount: 12, seatCount: 2);
        Assert.Equal(2, split.Count);
        Assert.True(split[0].Enabled);
        Assert.True(split[1].Enabled);
        // Seat masks must not overlap each other and must leave cores 0..3 for host console.
        Assert.Equal(0L, split[0].ProcessorMask & split[1].ProcessorMask);
        Assert.Equal(0L, split[0].ProcessorMask & 0x0FL);
        Assert.Equal(0L, split[1].ProcessorMask & 0x0FL);
    }

    [Fact]
    public void GpuSelectionHelper_MarksDedicatedHardwareEncoderAsRecommended()
    {
        var adapters = new[]
        {
            new GpuAdapterInfo("0x0-0x1", "Intel UHD 770", "Intel", 512, 0, 2, 0, SupportsHardwareEncoding: true, IsIntegrated: true),
            new GpuAdapterInfo("0x0-0x2", "NVIDIA RTX 4070", "NVIDIA", 12288, 1, 0, 0, SupportsHardwareEncoding: true, IsIntegrated: false)
        };

        var options = GpuSelectionHelper.BuildOptions(adapters);
        Assert.Equal(3, options.Count);
        Assert.Null(options[0].AdapterLuid); // Auto
        Assert.False(options[1].Recommended); // iGPU
        Assert.True(options[2].Recommended);  // dGPU with HW encoder

        var selection = GpuSelectionHelper.CreateSelection(options[2]);
        Assert.Equal("0x0-0x2", selection.PreferredAdapterLuid);
        Assert.Equal("NVIDIA RTX 4070", selection.PreferredAdapterName);
    }

    [Fact]
    public void ProfileEditorViewModel_ValidatesAndBuildsProfileWithGpuAndCpuAffinity()
    {
        var editor = new ProfileEditorViewModel
        {
            Name = "winduo-seat2",
            Width = 1920,
            Height = 1080,
            RefreshRateHz = 60,
            DpiScalePercent = 100
        };

        var gpuOptions = GpuSelectionHelper.BuildOptions(
        [
            new GpuAdapterInfo("0x0-0x2", "NVIDIA RTX 4070", "NVIDIA", 12288, 1, 0, 0, true, false)
        ]);
        editor.ApplyGpuOption(gpuOptions[1]);
        editor.ApplyCpuCores([8, 9, 10, 11], logicalProcessorCount: 16);

        var validation = editor.Validate(logicalProcessorCount: 16);
        Assert.True(validation.IsValid);
        Assert.Empty(validation.Errors);
        Assert.Empty(validation.Warnings);

        var built = editor.BuildProfile();
        Assert.Equal("winduo-seat2", built.Name);
        Assert.Equal("0x0-0x2", built.Gpu.PreferredAdapterLuid);
        Assert.True(built.CpuAffinity.Enabled);
        Assert.Equal(0x0F00L, built.CpuAffinity.ProcessorMask);

        // Invalid high DPI without normalization triggers #154 warning.
        editor.DpiScalePercent = 150;
        editor.NormalizeDpiOnStart = false;
        var warnValidation = editor.Validate(logicalProcessorCount: 16);
        Assert.True(warnValidation.IsValid);
        Assert.Contains(warnValidation.Warnings, w => w.Contains("#154", StringComparison.Ordinal));
    }
}
