using System.IO.Pipes;
using WinDuo.Core.Domain;
using WinDuo.Core.Services;

namespace WinDuo.Core.Ipc;

/// <summary>
/// Cross-platform named pipe factory (Linux/macOS Unix domain socket pipes restricted to current user).
/// Windows uses <c>WindowsPipeServerFactory</c> with SID-based SYSTEM/Administrators ACL and
/// <c>PIPE_REJECT_REMOTE_CLIENTS</c>.
/// </summary>
public sealed class CrossPlatformPipeServerFactory : INamedPipeServerFactory
{
    public NamedPipeServerStream CreateServerStream(string pipeName, int maxServerInstances) =>
        new(
            pipeName,
            PipeDirection.InOut,
            maxServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
}

public sealed record WinDuoIpcServerOptions(
    string PipeName = WinDuoIpcConstants.DefaultPipeName,
    int MaxServerInstances = NamedPipeServerStream.MaxAllowedServerInstances,
    int MaxMessageBytes = WinDuoIpcConstants.MaxMessageBytes,
    TimeSpan? RequestTimeout = null);

/// <summary>
/// Named-pipe IPC server hosted by <c>WinDuo.Service</c>. Handles concurrent client requests,
/// enforces protocol version and payload size limits, and dispatches to <see cref="InstanceManager"/>.
/// </summary>
public sealed class WinDuoIpcServer(
    InstanceManager instanceManager,
    INamedPipeServerFactory pipeFactory,
    WinDuoIpcServerOptions? options = null)
{
    private readonly WinDuoIpcServerOptions _options = options ?? new WinDuoIpcServerOptions();
    private readonly TimeSpan _requestTimeout = options?.RequestTimeout ?? WinDuoIpcConstants.DefaultRequestTimeout;

    public string PipeName => _options.PipeName;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var activeHandlers = new List<Task>();
        var lockObj = new Lock();

        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = pipeFactory.CreateServerStream(_options.PipeName, _options.MaxServerInstances);
                await server.WaitForConnectionAsync(cancellationToken);

                NamedPipeServerStream connectedPipe = server;
                server = null;

                Task handler = Task.Run(async () =>
                {
                    await using (connectedPipe)
                    {
                        await HandleConnectionAsync(connectedPipe, cancellationToken);
                    }
                }, CancellationToken.None);

                lock (lockObj)
                {
                    activeHandlers.RemoveAll(t => t.IsCompleted);
                    activeHandlers.Add(handler);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                if (server is not null)
                {
                    await server.DisposeAsync();
                }

                break;
            }
            catch (IOException)
            {
                if (server is not null)
                {
                    await server.DisposeAsync();
                }
            }
        }

        Task[] remaining;
        lock (lockObj)
        {
            remaining = [.. activeHandlers];
        }

        if (remaining.Length > 0)
        {
            try
            {
                await Task.WhenAll(remaining).WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            }
            catch (TimeoutException)
            {
                // Bounded shutdown wait elapsed.
            }
        }
    }

    private async Task HandleConnectionAsync(NamedPipeServerStream pipe, CancellationToken shutdownToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
        cts.CancelAfter(_requestTimeout);

        IpcResponse response;
        try
        {
            var request = await IpcFraming.ReadMessageAsync<IpcRequest>(pipe, _options.MaxMessageBytes, cts.Token);
            response = await DispatchAsync(request, cts.Token);
        }
        catch (IpcProtocolException ex)
        {
            response = Error(ex.ErrorCode, ex.Message);
        }
        catch (OperationCanceledException)
        {
            response = Error(IpcErrorCode.InternalError, "IPC request timed out or service is stopping.");
        }
#pragma warning disable CA1031 // Server loop must convert unexpected errors into a structured response instead of crashing the service.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            response = Error(IpcErrorCode.InternalError, ex.Message);
        }

        try
        {
            await IpcFraming.WriteMessageAsync(pipe, response, _options.MaxMessageBytes, cts.Token);
            if (OperatingSystem.IsWindows())
            {
                pipe.WaitForPipeDrain();
            }
        }
        catch (IOException)
        {
            // Client disconnected before reading the response.
        }
        catch (OperationCanceledException)
        {
            // Service shutting down or write timed out.
        }
    }

    private async Task<IpcResponse> DispatchAsync(IpcRequest request, CancellationToken cancellationToken)
    {
        if (request.ProtocolVersion != WinDuoIpcConstants.ProtocolVersion)
        {
            return Error(
                IpcErrorCode.UnsupportedVersion,
                $"Unsupported IPC protocol version {request.ProtocolVersion}; server expects version {WinDuoIpcConstants.ProtocolVersion}.");
        }

        if (string.IsNullOrWhiteSpace(request.Command))
        {
            return Error(IpcErrorCode.InvalidRequest, "IPC command cannot be empty.");
        }

        try
        {
            switch (request.Command.ToLowerInvariant())
            {
                case "ping":
                    return new IpcResponse(WinDuoIpcConstants.ProtocolVersion, Ok: true);

                case "list":
                    {
                        var instances = await instanceManager.ListInstancesAsync(cancellationToken);
                        return new IpcResponse(WinDuoIpcConstants.ProtocolVersion, Ok: true, Instances: instances);
                    }

                case "status":
                    {
                        var name = ParseRequiredInstance(request.InstanceName);
                        var instance = await instanceManager.GetInstanceAsync(name, cancellationToken);
                        if (instance is null)
                        {
                            return Error(IpcErrorCode.NotFound, $"Unknown instance '{name}'.");
                        }

                        return new IpcResponse(WinDuoIpcConstants.ProtocolVersion, Ok: true, Instance: instance);
                    }

                case "start":
                    {
                        var name = ParseRequiredInstance(request.InstanceName);
                        var runtime = await instanceManager.StartInstanceAsync(name, cancellationToken);
                        return new IpcResponse(WinDuoIpcConstants.ProtocolVersion, Ok: true, Runtime: runtime);
                    }

                case "stop":
                    {
                        var name = ParseRequiredInstance(request.InstanceName);
                        await instanceManager.StopInstanceAsync(name, cancellationToken);
                        return new IpcResponse(WinDuoIpcConstants.ProtocolVersion, Ok: true);
                    }

                case "recover":
                    {
                        var name = ParseRequiredInstance(request.InstanceName);
                        var runtime = await instanceManager.RecoverInstanceAsync(name, cancellationToken);
                        return new IpcResponse(WinDuoIpcConstants.ProtocolVersion, Ok: true, Runtime: runtime);
                    }

                case "logs":
                    {
                        var logs = instanceManager.GetLogs(request.InstanceName, request.LastLogs);
                        return new IpcResponse(WinDuoIpcConstants.ProtocolVersion, Ok: true, Logs: logs);
                    }

                default:
                    return Error(IpcErrorCode.InvalidRequest, $"Unknown IPC command '{request.Command}'.");
            }
        }
        catch (PlatformNotSupportedException ex)
        {
            return Error(IpcErrorCode.PlatformNotSupported, ex.Message);
        }
        catch (KeyNotFoundException ex)
        {
            return Error(IpcErrorCode.NotFound, ex.Message);
        }
        catch (ArgumentException ex)
        {
            return Error(IpcErrorCode.InvalidRequest, ex.Message);
        }
        catch (Exception ex) when (ex is InvalidOperationException or SessionStartException)
        {
            return Error(IpcErrorCode.InvalidOperation, ex.Message);
        }
    }

    private static InstanceName ParseRequiredInstance(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new ArgumentException("Missing required instance name.");
        }

        return InstanceName.Parse(raw);
    }

    private static IpcResponse Error(IpcErrorCode code, string message) =>
        new(WinDuoIpcConstants.ProtocolVersion, Ok: false, ErrorCode: code, ErrorMessage: message);
}
