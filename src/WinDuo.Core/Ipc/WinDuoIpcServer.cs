using System.ComponentModel;
using System.IO.Pipes;
using WinDuo.Core.Domain;
using WinDuo.Core.Services;

namespace WinDuo.Core.Ipc;

/// <summary>
/// Cross-platform named pipe factory (Linux/macOS Unix domain socket pipes restricted to current user).
/// Windows uses <c>WindowsPipeServerFactory</c> with SID-based SYSTEM/Administrators ACL,
/// <c>PIPE_REJECT_REMOTE_CLIENTS</c>, and <c>FILE_FLAG_FIRST_PIPE_INSTANCE</c>.
/// </summary>
public sealed class CrossPlatformPipeServerFactory : INamedPipeServerFactory
{
    public NamedPipeServerStream CreateServerStream(string pipeName, int maxServerInstances, bool isFirstInstance = false)
    {
        _ = isFirstInstance;
        return new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            maxServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    }
}

public sealed record WinDuoIpcServerOptions(
    string PipeName = WinDuoIpcConstants.DefaultPipeName,
    int MaxServerInstances = NamedPipeServerStream.MaxAllowedServerInstances,
    int MaxMessageBytes = WinDuoIpcConstants.MaxMessageBytes,
    TimeSpan? IoTimeout = null,
    TimeSpan? QuickOperationTimeout = null,
    TimeSpan? LongOperationTimeout = null,
    TimeSpan? InitialErrorBackoff = null,
    TimeSpan? MaxErrorBackoff = null);

/// <summary>
/// Named-pipe IPC server hosted by <c>WinDuo.Service</c>.
/// Maintains at least one listening pipe instance open at all times so the underlying Unix socket
/// or Windows pipe endpoint never closes between concurrent accepts, separates I/O timeout from
/// operation timeout, truncates oversized log responses to the most recent fitting events, and
/// applies bounded backoff on transient <see cref="IOException"/>/<see cref="Win32Exception"/>.
/// </summary>
public sealed class WinDuoIpcServer(
    InstanceManager instanceManager,
    INamedPipeServerFactory pipeFactory,
    WinDuoIpcServerOptions? options = null,
    SessionEventJournal? journal = null)
{
    private readonly WinDuoIpcServerOptions _options = options ?? new WinDuoIpcServerOptions();
    private readonly TimeSpan _ioTimeout = options?.IoTimeout ?? WinDuoIpcConstants.DefaultIoTimeout;
    private readonly TimeSpan _quickOpTimeout = options?.QuickOperationTimeout ?? WinDuoIpcConstants.DefaultQuickOperationTimeout;
    private readonly TimeSpan _longOpTimeout = options?.LongOperationTimeout ?? WinDuoIpcConstants.DefaultLongOperationTimeout;
    private readonly TimeSpan _initialBackoff = options?.InitialErrorBackoff ?? TimeSpan.FromMilliseconds(100);
    private readonly TimeSpan _maxBackoff = options?.MaxErrorBackoff ?? TimeSpan.FromSeconds(5);

    public string PipeName => _options.PipeName;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var activeHandlers = new List<Task>();
        var lockObj = new Lock();

        // Create the very first pipe instance with isFirstInstance: true (FILE_FLAG_FIRST_PIPE_INSTANCE on Windows).
        // If another process already owns the pipe, fail loudly on startup.
        NamedPipeServerStream? listening = pipeFactory.CreateServerStream(_options.PipeName, _options.MaxServerInstances, isFirstInstance: true);
        TimeSpan currentBackoff = _initialBackoff;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    if (listening is null)
                    {
                        listening = pipeFactory.CreateServerStream(_options.PipeName, _options.MaxServerInstances, isFirstInstance: false);
                    }

                    await listening.WaitForConnectionAsync(cancellationToken);
                    currentBackoff = _initialBackoff;

                    // Keep the endpoint continuously alive: open the NEXT listening instance BEFORE
                    // handing off the accepted pipe to a background handler that will dispose it.
                    NamedPipeServerStream accepted = listening;
                    listening = null;

                    try
                    {
                        listening = pipeFactory.CreateServerStream(_options.PipeName, _options.MaxServerInstances, isFirstInstance: false);
                    }
                    catch (Exception ex) when (ex is IOException or Win32Exception)
                    {
                        journal?.Record("ipc", SessionEventLevel.Warning, $"Failed to pre-allocate next pipe listener: {ex.Message}");
                        listening = null;
                    }

                    Task handler = Task.Run(async () =>
                    {
                        await using (accepted)
                        {
                            await HandleConnectionAsync(accepted, cancellationToken);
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
                    break;
                }
                catch (Exception ex) when (ex is IOException or Win32Exception)
                {
                    journal?.Record("ipc", SessionEventLevel.Warning, $"IPC listener error ({ex.GetType().Name}): {ex.Message}. Backing off {currentBackoff.TotalMilliseconds:0}ms.");
                    if (listening is not null)
                    {
                        await listening.DisposeAsync();
                        listening = null;
                    }

                    try
                    {
                        await Task.Delay(currentBackoff, cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    long doubledMs = Math.Min((long)(currentBackoff.TotalMilliseconds * 2), (long)_maxBackoff.TotalMilliseconds);
                    currentBackoff = TimeSpan.FromMilliseconds(Math.Max(doubledMs, 10));
                }
            }
        }
        finally
        {
            if (listening is not null)
            {
                await listening.DisposeAsync();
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
    }

    private async Task HandleConnectionAsync(NamedPipeServerStream pipe, CancellationToken shutdownToken)
    {
        IpcResponse response;
        try
        {
            IpcRequest request;
            using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken))
            {
                readCts.CancelAfter(_ioTimeout);
                request = await IpcFraming.ReadMessageAsync<IpcRequest>(pipe, _options.MaxMessageBytes, readCts.Token);
            }

            TimeSpan opTimeout = IsLongOperation(request.Command) ? _longOpTimeout : _quickOpTimeout;
            using var opCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
            opCts.CancelAfter(opTimeout);
            response = await DispatchAsync(request, opCts.Token);
        }
        catch (IpcProtocolException ex)
        {
            response = Error(ex.ErrorCode, ex.Message);
        }
        catch (EndOfStreamException)
        {
            return;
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

        await WriteResponseSafeAsync(pipe, response, shutdownToken);
    }

    private async Task WriteResponseSafeAsync(NamedPipeServerStream pipe, IpcResponse response, CancellationToken shutdownToken)
    {
        using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
        writeCts.CancelAfter(_ioTimeout);

        try
        {
            await IpcFraming.WriteMessageAsync(pipe, response, _options.MaxMessageBytes, writeCts.Token);
            if (OperatingSystem.IsWindows())
            {
                pipe.WaitForPipeDrain();
            }
        }
        catch (IpcProtocolException ex) when (ex.ErrorCode == IpcErrorCode.MessageTooLarge)
        {
            var fallback = Error(IpcErrorCode.MessageTooLarge, ex.Message);
            try
            {
                await IpcFraming.WriteMessageAsync(pipe, fallback, _options.MaxMessageBytes, writeCts.Token);
                if (OperatingSystem.IsWindows())
                {
                    pipe.WaitForPipeDrain();
                }
            }
            catch (Exception inner) when (inner is IOException or OperationCanceledException or IpcProtocolException)
            {
                // Best-effort structured error delivery failed.
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            // Client disconnected or shutdown/timeout elapsed.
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

                case "remove-profile":
                    {
                        var name = ParseRequiredInstance(request.InstanceName);
                        bool removed = await instanceManager.RemoveProfileAsync(name, cancellationToken);
                        return new IpcResponse(WinDuoIpcConstants.ProtocolVersion, Ok: true, Removed: removed);
                    }

                case "logs":
                    {
                        var all = instanceManager.GetLogs(request.InstanceName, request.LastLogs);
                        return BuildFittedLogsResponse(all);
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

    private IpcResponse BuildFittedLogsResponse(IReadOnlyList<SessionEvent> events)
    {
        var full = new IpcResponse(
            WinDuoIpcConstants.ProtocolVersion,
            Ok: true,
            Logs: events,
            LogsTruncated: false,
            TotalLogsAvailable: events.Count);

        if (IpcFraming.MeasureSerializedBytes(full) <= _options.MaxMessageBytes)
        {
            return full;
        }

        // Binary search for the largest suffix (most recent events) that fits inside MaxMessageBytes.
        int lo = 0;
        int hi = events.Count;
        IpcResponse best = new(
            WinDuoIpcConstants.ProtocolVersion,
            Ok: true,
            Logs: [],
            LogsTruncated: true,
            TotalLogsAvailable: events.Count);

        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) / 2);
            IReadOnlyList<SessionEvent> slice = mid == 0 ? [] : events.Skip(events.Count - mid).ToList();
            var candidate = new IpcResponse(
                WinDuoIpcConstants.ProtocolVersion,
                Ok: true,
                Logs: slice,
                LogsTruncated: true,
                TotalLogsAvailable: events.Count);

            if (IpcFraming.MeasureSerializedBytes(candidate) <= _options.MaxMessageBytes)
            {
                best = candidate;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return best;
    }

    private static bool IsLongOperation(string? command) =>
        command is not null &&
        command.ToLowerInvariant() is "start" or "stop" or "recover";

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
