using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text;
using WinDuo.Cli;
using WinDuo.Core.Domain;
using WinDuo.Core.Ipc;
using WinDuo.Core.Services;
using WinDuo.TestDoubles;
using Xunit;

namespace WinDuo.Service.Tests;

/// <summary>
/// End-to-end tests over real named pipes (<see cref="NamedPipeServerStream"/> /
/// <see cref="NamedPipeClientStream"/>) executing on Linux.
/// </summary>
public sealed class IpcNamedPipeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "winduo-ipc-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private (WinDuoIpcServer Server, JsonConfigurationStore Store, string PipeName) CreateServer(int maxMessageBytes = WinDuoIpcConstants.MaxMessageBytes)
    {
        string pipeName = $"winduo-test-{Guid.NewGuid():N}";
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
        var server = new WinDuoIpcServer(
            manager,
            new CrossPlatformPipeServerFactory(),
            new WinDuoIpcServerOptions(PipeName: pipeName, MaxMessageBytes: maxMessageBytes, RequestTimeout: TimeSpan.FromSeconds(5)));

        return (server, store, pipeName);
    }

    [Fact]
    public async Task RealPipe_StartOnOneConnection_VisibleOnAnotherConnectionViaCli()
    {
        var (server, store, pipeName) = CreateServer();
        using var cts = new CancellationTokenSource();
        Task serverTask = server.RunAsync(cts.Token);

        try
        {
            // Connection 1: CLI starts winduo-seat1
            var out1 = new StringWriter();
            var err1 = new StringWriter();
            var cli1 = new CliApplication(new WinDuoIpcClient(pipeName), store, out1, err1);
            Assert.Equal(0, await cli1.RunAsync(["start", "winduo-seat1"]));
            Assert.Contains("Started 'winduo-seat1'", out1.ToString(), StringComparison.Ordinal);

            // Connection 2: fresh CLI instance queries status, list, and logs
            var out2 = new StringWriter();
            var err2 = new StringWriter();
            var cli2 = new CliApplication(new WinDuoIpcClient(pipeName), store, out2, err2);
            Assert.Equal(0, await cli2.RunAsync(["status", "winduo-seat1"]));
            Assert.Equal(0, await cli2.RunAsync(["list"]));
            Assert.Equal(0, await cli2.RunAsync(["logs", "winduo-seat1", "--last", "10"]));

            string output2 = out2.ToString();
            Assert.Contains("State:       Running", output2, StringComparison.Ordinal);
            Assert.Contains("127.0.0.2", output2, StringComparison.Ordinal);
            Assert.Contains("Starting session.", output2, StringComparison.Ordinal);

            // Connection 3: fresh CLI instance recovers and stops
            var out3 = new StringWriter();
            var err3 = new StringWriter();
            var cli3 = new CliApplication(new WinDuoIpcClient(pipeName), store, out3, err3);
            Assert.Equal(0, await cli3.RunAsync(["recover", "winduo-seat1"]));
            Assert.Equal(0, await cli3.RunAsync(["stop", "winduo-seat1"]));
            Assert.Empty(err1.ToString());
            Assert.Empty(err2.ToString());
            Assert.Empty(err3.ToString());
        }
        finally
        {
            await cts.CancelAsync();
            await serverTask;
        }
    }

    [Fact]
    public async Task RealPipe_ServiceNotRunning_FailsClearlyWithoutLocalFallback()
    {
        string deadPipe = $"winduo-dead-{Guid.NewGuid():N}";
        var client = new WinDuoIpcClient(deadPipe, connectTimeout: TimeSpan.FromMilliseconds(200));
        var store = new JsonConfigurationStore(Path.Combine(_dir, "winduo.json"));
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var cli = new CliApplication(client, store, stdout, stderr);

        await Assert.ThrowsAsync<WinDuoServiceUnavailableException>(() => client.ListInstancesAsync());

        int code = await cli.RunAsync(["start", "winduo-seat1"]);
        Assert.Equal(3, code);
        Assert.Contains("Service unavailable", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("no local fallback", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RealPipe_InvalidJsonMessage_ReturnsInvalidRequestAndServerStaysHealthy()
    {
        var (server, _, pipeName) = CreateServer();
        using var cts = new CancellationTokenSource();
        Task serverTask = server.RunAsync(cts.Token);

        try
        {
            await using (var raw = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                await raw.ConnectAsync(3000);
                byte[] garbage = Encoding.UTF8.GetBytes("{not valid json!!!");
                byte[] header = new byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(header, checked((uint)garbage.Length));
                await raw.WriteAsync(header);
                await raw.WriteAsync(garbage);
                await raw.FlushAsync();

                var response = await IpcFraming.ReadMessageAsync<IpcResponse>(raw);
                Assert.False(response.Ok);
                Assert.Equal(IpcErrorCode.InvalidRequest, response.ErrorCode);
            }

            // Prove server is still healthy after malformed message
            var list = await new WinDuoIpcClient(pipeName).ListInstancesAsync();
            Assert.Single(list);
        }
        finally
        {
            await cts.CancelAsync();
            await serverTask;
        }
    }

    [Fact]
    public async Task RealPipe_MessageTooLarge_RejectedImmediatelyAndServerStaysHealthy()
    {
        var (server, _, pipeName) = CreateServer(maxMessageBytes: 1024);
        using var cts = new CancellationTokenSource();
        Task serverTask = server.RunAsync(cts.Token);

        try
        {
            await using (var raw = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                await raw.ConnectAsync(3000);
                byte[] header = new byte[4];
                // Claim a 10 MiB payload without sending it — server must reject from header alone.
                BinaryPrimitives.WriteUInt32LittleEndian(header, 10 * 1024 * 1024);
                await raw.WriteAsync(header);
                await raw.FlushAsync();

                var response = await IpcFraming.ReadMessageAsync<IpcResponse>(raw);
                Assert.False(response.Ok);
                Assert.Equal(IpcErrorCode.MessageTooLarge, response.ErrorCode);
            }

            var list = await new WinDuoIpcClient(pipeName).ListInstancesAsync();
            Assert.Single(list);
        }
        finally
        {
            await cts.CancelAsync();
            await serverTask;
        }
    }

    [Fact]
    public async Task RealPipe_IncompatibleProtocolVersion_ReturnsUnsupportedVersion()
    {
        var (server, _, pipeName) = CreateServer();
        using var cts = new CancellationTokenSource();
        Task serverTask = server.RunAsync(cts.Token);

        try
        {
            var client = new WinDuoIpcClient(pipeName);
            var response = await client.SendRawAsync(new IpcRequest(ProtocolVersion: 99, Command: "list"));
            Assert.False(response.Ok);
            Assert.Equal(IpcErrorCode.UnsupportedVersion, response.ErrorCode);
            Assert.Contains("99", response.ErrorMessage, StringComparison.Ordinal);
        }
        finally
        {
            await cts.CancelAsync();
            await serverTask;
        }
    }

    [Fact]
    public async Task RealPipe_ConcurrentRequests_AllSucceedCleanly()
    {
        var (server, _, pipeName) = CreateServer();
        using var cts = new CancellationTokenSource();
        Task serverTask = server.RunAsync(cts.Token);

        try
        {
            var client = new WinDuoIpcClient(pipeName);
            await client.StartInstanceAsync(InstanceName.Parse("winduo-seat1"));

            var tasks = Enumerable.Range(0, 16).Select(i => Task.Run(async () =>
            {
                var c = new WinDuoIpcClient(pipeName);
                if (i % 2 == 0)
                {
                    var items = await c.ListInstancesAsync();
                    Assert.Single(items);
                    Assert.Equal(SessionState.Running, items[0].Runtime?.State);
                }
                else
                {
                    var status = await c.GetInstanceAsync(InstanceName.Parse("winduo-seat1"));
                    Assert.NotNull(status);
                    Assert.Equal(SessionState.Running, status.Runtime?.State);
                }
            }));

            await Task.WhenAll(tasks);
        }
        finally
        {
            await cts.CancelAsync();
            await serverTask;
        }
    }
}
