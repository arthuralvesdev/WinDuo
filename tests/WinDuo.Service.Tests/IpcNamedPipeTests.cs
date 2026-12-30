using System.Buffers.Binary;
using System.ComponentModel;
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

    private (WinDuoIpcServer Server, JsonConfigurationStore Store, SessionEventJournal Journal, FakeSessionPlatform Platform, string PipeName) CreateServer(
        int maxMessageBytes = WinDuoIpcConstants.MaxMessageBytes,
        INamedPipeServerFactory? pipeFactory = null,
        TimeSpan? ioTimeout = null,
        TimeSpan? quickOpTimeout = null,
        TimeSpan? longOpTimeout = null,
        TimeSpan? initialBackoff = null)
    {
        string pipeName = $"winduo-test-{Guid.NewGuid():N}";
        var store = new JsonConfigurationStore(Path.Combine(_dir, "winduo.json"));
        var journal = new SessionEventJournal();
        var platform = new FakeSessionPlatform();
        var orchestrator = new SessionOrchestrator(
            new PortAllocator(),
            platform,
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
            pipeFactory ?? new CrossPlatformPipeServerFactory(),
            new WinDuoIpcServerOptions(
                PipeName: pipeName,
                MaxMessageBytes: maxMessageBytes,
                IoTimeout: ioTimeout ?? TimeSpan.FromSeconds(5),
                QuickOperationTimeout: quickOpTimeout ?? TimeSpan.FromSeconds(5),
                LongOperationTimeout: longOpTimeout ?? TimeSpan.FromSeconds(10),
                InitialErrorBackoff: initialBackoff ?? TimeSpan.FromMilliseconds(25),
                MaxErrorBackoff: TimeSpan.FromMilliseconds(100)),
            journal);

        return (server, store, journal, platform, pipeName);
    }

    [Fact]
    public async Task RealPipe_StartOnOneConnection_VisibleOnAnotherConnectionViaCli()
    {
        var (server, store, _, _, pipeName) = CreateServer();
        using var cts = new CancellationTokenSource();
        Task serverTask = server.RunAsync(cts.Token);

        try
        {
            var out1 = new StringWriter();
            var err1 = new StringWriter();
            var cli1 = new CliApplication(new WinDuoIpcClient(pipeName), store, out1, err1);
            Assert.Equal(0, await cli1.RunAsync(["start", "winduo-seat1"]));
            Assert.Contains("Started 'winduo-seat1'", out1.ToString(), StringComparison.Ordinal);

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
    public async Task RealPipe_DelayedNextInstanceFactory_KeepsSocketAliveDeterministically()
    {
        // Deterministic test for item 1: delaying creation of the next listening instance by 120ms
        // would close the shared Unix socket if the accepted pipe were disposed before the next
        // listener opened. Because RunAsync opens the next listener BEFORE dispatching/disposing
        // the accepted pipe, sequential and concurrent clients always succeed.
        var factory = new DelayedPipeServerFactory(TimeSpan.FromMilliseconds(120));
        var (server, _, _, _, pipeName) = CreateServer(pipeFactory: factory);
        using var cts = new CancellationTokenSource();
        Task serverTask = server.RunAsync(cts.Token);

        try
        {
            var client = new WinDuoIpcClient(pipeName);
            var t1 = client.ListInstancesAsync();
            var t2 = client.ListInstancesAsync();
            var t3 = client.ListInstancesAsync();

            var results = await Task.WhenAll(t1, t2, t3);
            Assert.All(results, r => Assert.Single(r));
            Assert.True(factory.FirstInstanceFlags[0]);
            Assert.All(factory.FirstInstanceFlags.Skip(1), flag => Assert.False(flag));
        }
        finally
        {
            await cts.CancelAsync();
            await serverTask;
        }
    }

    [Fact]
    public async Task RealPipe_FullJournal2000Events_TruncatesToMostRecentFittingEvents()
    {
        var (server, store, journal, _, pipeName) = CreateServer();
        string padding = new('x', 110);
        for (int i = 0; i < 2000; i++)
        {
            journal.Record("winduo-seat1", SessionEventLevel.Info, $"evt-{i:D4}-{padding}");
        }

        using var cts = new CancellationTokenSource();
        Task serverTask = server.RunAsync(cts.Token);

        try
        {
            var client = new WinDuoIpcClient(pipeName);
            var result = await client.GetLogsAsync("winduo-seat1", last: 2000);

            Assert.True(result.Truncated);
            Assert.Equal(2000, result.TotalAvailable);
            Assert.InRange(result.Events.Count, 100, 1999);
            Assert.Contains("evt-1999-", result.Events[^1].Message, StringComparison.Ordinal);

            // CLI surfaces the truncation notice on stderr.
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            var cli = new CliApplication(client, store, stdout, stderr);
            Assert.Equal(0, await cli.RunAsync(["logs", "winduo-seat1", "--last", "2000"]));
            Assert.Contains("truncated", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await cts.CancelAsync();
            await serverTask;
        }
    }

    [Fact]
    public async Task RealPipe_OversizedNonLogResponse_ReturnsStructuredMessageTooLargeError()
    {
        // Tight server response limit so 'list' (which serializes a full profile) exceeds it.
        var (server, _, _, _, pipeName) = CreateServer(maxMessageBytes: 220);
        using var cts = new CancellationTokenSource();
        Task serverTask = server.RunAsync(cts.Token);

        try
        {
            var client = new WinDuoIpcClient(pipeName, maxMessageBytes: 4096);
            var response = await client.SendRawAsync(new IpcRequest(WinDuoIpcConstants.ProtocolVersion, "list"));
            Assert.False(response.Ok);
            Assert.Equal(IpcErrorCode.MessageTooLarge, response.ErrorCode);
        }
        finally
        {
            await cts.CancelAsync();
            await serverTask;
        }
    }

    [Fact]
    public async Task RealPipe_SlowStartExceedingIoTimeout_SucceedsWithinLongOperationTimeout()
    {
        var (server, _, _, platform, pipeName) = CreateServer(
            ioTimeout: TimeSpan.FromMilliseconds(150),
            quickOpTimeout: TimeSpan.FromMilliseconds(200),
            longOpTimeout: TimeSpan.FromSeconds(3));

        // EnsureSession takes longer than ioTimeout (150ms), simulating slow first Windows logon.
        platform.EnsureSessionDelay = TimeSpan.FromMilliseconds(350);

        using var cts = new CancellationTokenSource();
        Task serverTask = server.RunAsync(cts.Token);

        try
        {
            var client = new WinDuoIpcClient(
                pipeName,
                ioTimeout: TimeSpan.FromMilliseconds(150),
                quickOperationTimeout: TimeSpan.FromMilliseconds(200),
                longOperationTimeout: TimeSpan.FromSeconds(3));

            var runtime = await client.StartInstanceAsync(InstanceName.Parse("winduo-seat1"));
            Assert.Equal(SessionState.Running, runtime.State);
        }
        finally
        {
            await cts.CancelAsync();
            await serverTask;
        }
    }

    [Fact]
    public async Task RealPipe_RemoveProfile_RefusedWhileSessionActiveViaService_AllowedAfterStop()
    {
        var (server, store, _, _, pipeName) = CreateServer();
        using var cts = new CancellationTokenSource();
        Task serverTask = server.RunAsync(cts.Token);

        try
        {
            var client = new WinDuoIpcClient(pipeName);
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            var cli = new CliApplication(client, store, stdout, stderr);

            Assert.Equal(0, await cli.RunAsync(["start", "winduo-seat1"]));

            // Must NOT remove active profile while service has it running.
            Assert.Equal(1, await cli.RunAsync(["config", "remove-profile", "winduo-seat1"]));
            Assert.Contains("Stop it first", stderr.ToString(), StringComparison.Ordinal);

            // Still present in config.
            var cfg = await store.LoadAsync();
            Assert.Contains(cfg.Profiles, p => p.Name == "winduo-seat1");

            // Stop and remove via service -> succeeds.
            Assert.Equal(0, await cli.RunAsync(["stop", "winduo-seat1"]));
            Assert.Equal(0, await cli.RunAsync(["config", "remove-profile", "winduo-seat1"]));
            var cfgAfter = await store.LoadAsync();
            Assert.DoesNotContain(cfgAfter.Profiles, p => p.Name == "winduo-seat1");
        }
        finally
        {
            await cts.CancelAsync();
            await serverTask;
        }
    }

    [Fact]
    public async Task RealPipe_TransientWin32AndIoExceptions_LoggedWithBackoffWithoutCrashingServer()
    {
        var factory = new FlakyPipeServerFactory([new Win32Exception(231, "simulated pipe busy"), new IOException("simulated transient IO")]);
        var (server, _, journal, _, pipeName) = CreateServer(pipeFactory: factory, initialBackoff: TimeSpan.FromMilliseconds(20));
        using var cts = new CancellationTokenSource();
        Task serverTask = server.RunAsync(cts.Token);

        try
        {
            var client = new WinDuoIpcClient(pipeName);
            // First request triggers pre-allocation of next listener (which throws Win32Exception),
            // loop recovers after backoff and serves the second request cleanly.
            var first = await client.ListInstancesAsync();
            Assert.Single(first);

            var second = await client.ListInstancesAsync();
            Assert.Single(second);

            var third = await client.ListInstancesAsync();
            Assert.Single(third);

            Assert.Contains(journal.Snapshot("ipc"), e => e.Level == SessionEventLevel.Warning);
        }
        finally
        {
            await cts.CancelAsync();
            await serverTask;
        }
    }

    [Fact]
    public async Task RealPipe_PostConnectDropOrTimeout_ReturnsExitCode4WithUnknownOutcomeWarning()
    {
        string dropPipe = $"winduo-drop-{Guid.NewGuid():N}";
        using var dropServer = new NamedPipeServerStream(dropPipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        Task acceptDrop = Task.Run(async () =>
        {
            await dropServer.WaitForConnectionAsync();
            // Read request then abruptly close without replying -> simulates mid-operation crash/drop.
            _ = await IpcFraming.ReadMessageAsync<IpcRequest>(dropServer);
            dropServer.Dispose();
        });

        var store = new JsonConfigurationStore(Path.Combine(_dir, "winduo.json"));
        var out1 = new StringWriter();
        var err1 = new StringWriter();
        var cli1 = new CliApplication(new WinDuoIpcClient(dropPipe), store, out1, err1);

        int dropCode = await cli1.RunAsync(["start", "winduo-seat1"]);
        await acceptDrop;
        Assert.Equal(4, dropCode);
        Assert.Contains("IPC communication error", err1.ToString(), StringComparison.Ordinal);
        Assert.Contains("winduo status", err1.ToString(), StringComparison.Ordinal);

        // Now test post-connect timeout.
        string stallPipe = $"winduo-stall-{Guid.NewGuid():N}";
        using var stallCts = new CancellationTokenSource();
        using var stallServer = new NamedPipeServerStream(stallPipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        Task acceptStall = Task.Run(async () =>
        {
            await stallServer.WaitForConnectionAsync(stallCts.Token);
            _ = await IpcFraming.ReadMessageAsync<IpcRequest>(stallServer, cancellationToken: stallCts.Token);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), stallCts.Token);
            }
            catch (OperationCanceledException)
            {
                // Expected cleanup.
            }
        });

        var out2 = new StringWriter();
        var err2 = new StringWriter();
        var fastTimeoutClient = new WinDuoIpcClient(
            stallPipe,
            ioTimeout: TimeSpan.FromMilliseconds(100),
            longOperationTimeout: TimeSpan.FromMilliseconds(100));
        var cli2 = new CliApplication(fastTimeoutClient, store, out2, err2);

        int stallCode = await cli2.RunAsync(["stop", "winduo-seat1"]);
        await stallCts.CancelAsync();
        await acceptStall;
        Assert.Equal(4, stallCode);
        Assert.Contains("Timed out", err2.ToString(), StringComparison.Ordinal);
        Assert.Contains("winduo status", err2.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RealPipe_ServiceNotRunning_FailsClearlyWithoutLocalFallback()
    {
        string deadPipe = $"winduo-dead-{Guid.NewGuid():N}";
        var client = new WinDuoIpcClient(deadPipe, connectTimeout: TimeSpan.FromMilliseconds(200), endpointProbe: PlatformEndpointProbe.Create());
        var store = new JsonConfigurationStore(Path.Combine(_dir, "winduo.json"));
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var cli = new CliApplication(client, store, stdout, stderr);

        var ex = await Assert.ThrowsAsync<WinDuoServiceUnavailableException>(() => client.ListInstancesAsync());
        Assert.Equal(ServiceUnavailableReason.NotRunning, ex.Reason);

        int code = await cli.RunAsync(["start", "winduo-seat1"]);
        Assert.Equal(3, code);
        Assert.Contains("Service unavailable", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("no local fallback", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RemoveProfile_AccessDenied_NeverFallsBackToLocalEdit()
    {
        var store = new JsonConfigurationStore(Path.Combine(_dir, "winduo.json"));
        _ = await store.LoadAsync();

        var accessDeniedClient = new WinDuoIpcClient(
            pipeName: $"winduo-denied-{Guid.NewGuid():N}",
            connectTimeout: TimeSpan.FromMilliseconds(200),
            streamConnector: (_, _) => Task.FromException<Stream>(new UnauthorizedAccessException("ERROR_ACCESS_DENIED")));

        var ex = await Assert.ThrowsAsync<WinDuoServiceUnavailableException>(() => accessDeniedClient.RemoveProfileAsync(InstanceName.Parse("winduo-seat1")));
        Assert.Equal(ServiceUnavailableReason.AccessDenied, ex.Reason);

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var cli = new CliApplication(accessDeniedClient, store, stdout, stderr);

        int code = await cli.RunAsync(["config", "remove-profile", "winduo-seat1"]);
        Assert.Equal(5, code);
        Assert.Contains("Access denied", stderr.ToString(), StringComparison.Ordinal);

        // Profile MUST remain intact in local config because the service may be running with active sessions.
        var cfg = await store.LoadAsync();
        Assert.Contains(cfg.Profiles, p => p.Name == "winduo-seat1");
    }

    [Fact]
    public async Task RemoveProfile_BusyOrUnresponsiveService_NeverFallsBackToLocalEdit()
    {
        var store = new JsonConfigurationStore(Path.Combine(_dir, "winduo.json"));
        _ = await store.LoadAsync();

        // Create a real pipe whose single instance is occupied (never calling WaitForConnectionAsync),
        // so the endpoint exists on disk while ConnectAsync times out.
        string busyPipe = $"winduo-busy-{Guid.NewGuid():N}";
        using var busyServer = new NamedPipeServerStream(
            busyPipe,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        // Occupy the single server instance with a client that never completes? Or just keep the server
        // created without accepting? On Linux, creating NamedPipeServerStream binds and listens on the socket,
        // so connect() succeeds immediately into the kernel backlog. To reliably simulate a connect timeout
        // against an existing endpoint, inject a connector that times out while using the real probe against
        // the live socket file created by busyServer!
        var busyClient = new WinDuoIpcClient(
            pipeName: busyPipe,
            connectTimeout: TimeSpan.FromMilliseconds(100),
            streamConnector: async (_, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                throw new TimeoutException("unreachable");
            });

        var ex = await Assert.ThrowsAsync<WinDuoServiceUnavailableException>(() => busyClient.RemoveProfileAsync(InstanceName.Parse("winduo-seat1")));
        Assert.Equal(ServiceUnavailableReason.Unresponsive, ex.Reason);

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var cli = new CliApplication(busyClient, store, stdout, stderr);

        int code = await cli.RunAsync(["config", "remove-profile", "winduo-seat1"]);
        Assert.Equal(4, code);
        Assert.Contains("Service unresponsive", stderr.ToString(), StringComparison.Ordinal);

        // Profile MUST remain intact in local config.
        var cfg = await store.LoadAsync();
        Assert.Contains(cfg.Profiles, p => p.Name == "winduo-seat1");
    }

    [Fact]
    public async Task RemoveProfile_UnknownProbeState_FailsClosedWithoutLocalEdit()
    {
        var store = new JsonConfigurationStore(Path.Combine(_dir, "winduo.json"));
        _ = await store.LoadAsync();

        var unknownProbeClient = new WinDuoIpcClient(
            pipeName: $"winduo-unknown-{Guid.NewGuid():N}",
            connectTimeout: TimeSpan.FromMilliseconds(100),
            endpointProbe: new FixedPipeEndpointProbe(PipeEndpointState.Unknown),
            streamConnector: (_, _) => Task.FromException<Stream>(new TimeoutException("connect timeout")));

        var ex = await Assert.ThrowsAsync<WinDuoServiceUnavailableException>(() => unknownProbeClient.ListInstancesAsync());
        Assert.Equal(ServiceUnavailableReason.Unresponsive, ex.Reason);

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var cli = new CliApplication(unknownProbeClient, store, stdout, stderr);

        int code = await cli.RunAsync(["config", "remove-profile", "winduo-seat1"]);
        Assert.Equal(4, code);

        var cfg = await store.LoadAsync();
        Assert.Contains(cfg.Profiles, p => p.Name == "winduo-seat1");
    }

    private sealed class FixedPipeEndpointProbe(PipeEndpointState state) : IPipeEndpointProbe
    {
        public PipeEndpointState Probe(string pipeName) => state;
    }

    [Fact]
    public async Task RealPipe_InvalidJsonMessage_ReturnsInvalidRequestAndServerStaysHealthy()
    {
        var (server, _, _, _, pipeName) = CreateServer();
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
        var (server, _, _, _, pipeName) = CreateServer(maxMessageBytes: 1024);
        using var cts = new CancellationTokenSource();
        Task serverTask = server.RunAsync(cts.Token);

        try
        {
            await using (var raw = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                await raw.ConnectAsync(3000);
                byte[] header = new byte[4];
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
        var (server, _, _, _, pipeName) = CreateServer();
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
        // On Windows, NamedPipeClientStream.ConnectAsync blocks a pool thread while it waits. All 16 clients
        // share this process with the server (unlike the real CLI), so make sure the server is not starved.
        ThreadPool.GetMinThreads(out int workers, out int io);
        ThreadPool.SetMinThreads(Math.Max(workers, 64), io);

        var (server, _, _, _, pipeName) = CreateServer();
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

    private sealed class DelayedPipeServerFactory(TimeSpan subsequentDelay) : INamedPipeServerFactory
    {
        private readonly CrossPlatformPipeServerFactory _inner = new();
        public List<bool> FirstInstanceFlags { get; } = [];

        public NamedPipeServerStream CreateServerStream(string pipeName, int maxServerInstances, bool isFirstInstance = false)
        {
            lock (FirstInstanceFlags)
            {
                FirstInstanceFlags.Add(isFirstInstance);
            }

            if (!isFirstInstance)
            {
                Thread.Sleep(subsequentDelay);
            }

            return _inner.CreateServerStream(pipeName, maxServerInstances, isFirstInstance);
        }
    }

    private sealed class FlakyPipeServerFactory(IEnumerable<Exception> subsequentFailures) : INamedPipeServerFactory
    {
        private readonly CrossPlatformPipeServerFactory _inner = new();
        private readonly Queue<Exception> _failures = new(subsequentFailures);

        public NamedPipeServerStream CreateServerStream(string pipeName, int maxServerInstances, bool isFirstInstance = false)
        {
            if (!isFirstInstance && _failures.TryDequeue(out var ex))
            {
                throw ex;
            }

            return _inner.CreateServerStream(pipeName, maxServerInstances, isFirstInstance);
        }
    }
}
