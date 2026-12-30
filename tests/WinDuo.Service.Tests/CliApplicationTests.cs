using WinDuo.Cli;
using WinDuo.Core.Platform;
using WinDuo.Core.Services;
using WinDuo.TestDoubles;
using Xunit;

namespace WinDuo.Service.Tests;

public sealed class CliApplicationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "winduo-cli-" + Guid.NewGuid().ToString("N"));
    private readonly FakeSessionPlatform _platform = new();
    private readonly FakeProcessRunner _processes = new();
    private readonly FakeCredentialStore _credentials = new();
    private readonly SessionEventJournal _journal = new();

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private (CliApplication Cli, StringWriter Out, StringWriter Err) CreateCli(bool supportedOs = true)
    {
        var store = new JsonConfigurationStore(Path.Combine(_dir, "winduo.json"));
        var platform = supportedOs ? (WinDuo.Core.Abstractions.ISessionPlatform)_platform : new UnsupportedSessionPlatform();
        var orchestrator = new SessionOrchestrator(
            new PortAllocator(), platform, _processes, new FakeRdpAdapter(), new FakeStreamingHost(), _credentials,
            new OrchestratorOptions("wfreerdp.exe", Path.Combine(_dir, "sunshine"), TimeSpan.FromSeconds(1)),
            _journal, new ManualTimeProvider());
        var manager = new InstanceManager(store, orchestrator, _journal);
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        return (new CliApplication(manager, store, stdout, stderr), stdout, stderr);
    }

    [Fact]
    public async Task HelpAndVersion_ReturnZero()
    {
        var (cli, stdout, stderr) = CreateCli();
        Assert.Equal(0, await cli.RunAsync(["--help"]));
        Assert.Contains("WinDuo CLI", stdout.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, await cli.RunAsync(["version"]));
        Assert.Contains("winduo ", stdout.ToString(), StringComparison.Ordinal);
        Assert.Empty(stderr.ToString());
    }

    [Fact]
    public async Task ConfigCommands_InitShowAddRemove_Work()
    {
        var (cli, stdout, _) = CreateCli();

        Assert.Equal(0, await cli.RunAsync(["config", "init"]));
        Assert.Equal(0, await cli.RunAsync(["config", "add-profile", "winduo-tv"]));
        Assert.Equal(0, await cli.RunAsync(["config", "show"]));
        Assert.Contains("winduo-tv", stdout.ToString(), StringComparison.Ordinal);

        Assert.Equal(0, await cli.RunAsync(["config", "remove-profile", "winduo-tv"]));
        Assert.Equal(1, await cli.RunAsync(["config", "remove-profile", "winduo-tv"]));
    }

    [Fact]
    public async Task LifecycleCommands_StartStatusListLogsRecoverStop_WorkWithTestPlatform()
    {
        var (cli, stdout, stderr) = CreateCli(supportedOs: true);

        Assert.Equal(0, await cli.RunAsync(["start", "winduo-seat1"]));
        Assert.Equal(0, await cli.RunAsync(["status", "winduo-seat1"]));
        Assert.Equal(0, await cli.RunAsync(["list"]));
        Assert.Equal(0, await cli.RunAsync(["logs", "winduo-seat1", "--last", "5"]));
        Assert.Equal(0, await cli.RunAsync(["recover", "winduo-seat1"]));
        Assert.Equal(0, await cli.RunAsync(["stop", "winduo-seat1"]));

        string output = stdout.ToString();
        Assert.Contains("Started 'winduo-seat1'", output, StringComparison.Ordinal);
        Assert.Contains("Recovered 'winduo-seat1'", output, StringComparison.Ordinal);
        Assert.Contains("Stopped 'winduo-seat1'", output, StringComparison.Ordinal);
        Assert.Empty(stderr.ToString());
    }

    [Fact]
    public async Task Start_OnUnsupportedPlatform_ReturnsExitCode2AndExplainsWhy()
    {
        var (cli, _, stderr) = CreateCli(supportedOs: false);

        int code = await cli.RunAsync(["start", "winduo-seat1"]);
        Assert.Equal(2, code);
        Assert.Contains("Windows 11", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownCommandAndInvalidName_ReturnExitCode1()
    {
        var (cli, _, stderr) = CreateCli();
        Assert.Equal(1, await cli.RunAsync(["bogus"]));
        Assert.Equal(1, await cli.RunAsync(["start", "not-prefixed"]));
        Assert.Contains("Unknown command", stderr.ToString(), StringComparison.Ordinal);
    }
}
