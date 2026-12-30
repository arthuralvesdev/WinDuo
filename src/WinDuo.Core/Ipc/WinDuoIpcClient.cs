using System.IO.Pipes;
using System.Net.Sockets;
using WinDuo.Core.Domain;
using WinDuo.Core.Services;

namespace WinDuo.Core.Ipc;

/// <summary>
/// Named-pipe IPC client used by <c>WinDuo.Cli</c> to send control requests to <c>WinDuo.Service</c>.
/// Fails clearly with <see cref="WinDuoServiceUnavailableException"/> if the service is not running,
/// and with <see cref="WinDuoIpcCommunicationException"/> if the pipe drops or times out after
/// connecting (flagging <see cref="WinDuoIpcCommunicationException.OperationOutcomeUnknown"/> for
/// mutating operations).
/// </summary>
public sealed class WinDuoIpcClient(
    string pipeName = WinDuoIpcConstants.DefaultPipeName,
    TimeSpan? connectTimeout = null,
    TimeSpan? ioTimeout = null,
    TimeSpan? quickOperationTimeout = null,
    TimeSpan? longOperationTimeout = null,
    int maxMessageBytes = WinDuoIpcConstants.MaxMessageBytes) : IWinDuoServiceClient
{
    private readonly TimeSpan _connectTimeout = connectTimeout ?? WinDuoIpcConstants.DefaultConnectTimeout;
    private readonly TimeSpan _ioTimeout = ioTimeout ?? WinDuoIpcConstants.DefaultIoTimeout;
    private readonly TimeSpan _quickOpTimeout = quickOperationTimeout ?? WinDuoIpcConstants.DefaultQuickOperationTimeout;
    private readonly TimeSpan _longOpTimeout = longOperationTimeout ?? WinDuoIpcConstants.DefaultLongOperationTimeout;

    public string PipeName { get; } = pipeName;

    public async Task<IReadOnlyList<InstanceSummary>> ListInstancesAsync(CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(new IpcRequest(WinDuoIpcConstants.ProtocolVersion, "list"), isMutating: false, isLongOperation: false, cancellationToken);
        return response.Instances ?? [];
    }

    public async Task<InstanceSummary?> GetInstanceAsync(InstanceName instance, CancellationToken cancellationToken = default)
    {
        var response = await SendRawAsync(
            new IpcRequest(WinDuoIpcConstants.ProtocolVersion, "status", instance.Value),
            isMutating: false,
            isLongOperation: false,
            cancellationToken);

        if (!response.Ok && response.ErrorCode == IpcErrorCode.NotFound)
        {
            return null;
        }

        ThrowIfError(response);
        return response.Instance;
    }

    public async Task<SessionRuntimeInfo> StartInstanceAsync(InstanceName instance, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(
            new IpcRequest(WinDuoIpcConstants.ProtocolVersion, "start", instance.Value),
            isMutating: true,
            isLongOperation: true,
            cancellationToken);

        return response.Runtime ?? throw new IpcProtocolException(IpcErrorCode.InternalError, "Service returned empty runtime info on start.");
    }

    public async Task StopInstanceAsync(InstanceName instance, CancellationToken cancellationToken = default) =>
        _ = await SendAsync(
            new IpcRequest(WinDuoIpcConstants.ProtocolVersion, "stop", instance.Value),
            isMutating: true,
            isLongOperation: true,
            cancellationToken);

    public async Task<SessionRuntimeInfo> RecoverInstanceAsync(InstanceName instance, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(
            new IpcRequest(WinDuoIpcConstants.ProtocolVersion, "recover", instance.Value),
            isMutating: true,
            isLongOperation: true,
            cancellationToken);

        return response.Runtime ?? throw new IpcProtocolException(IpcErrorCode.InternalError, "Service returned empty runtime info on recover.");
    }

    public async Task<bool> RemoveProfileAsync(InstanceName instance, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(
            new IpcRequest(WinDuoIpcConstants.ProtocolVersion, "remove-profile", instance.Value),
            isMutating: true,
            isLongOperation: false,
            cancellationToken);

        return response.Removed ?? false;
    }

    public async Task<IpcLogsResult> GetLogsAsync(
        string? instanceName = null,
        int? last = null,
        CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(
            new IpcRequest(WinDuoIpcConstants.ProtocolVersion, "logs", instanceName, last),
            isMutating: false,
            isLongOperation: false,
            cancellationToken);

        var events = response.Logs ?? [];
        return new IpcLogsResult(events, response.LogsTruncated, response.TotalLogsAvailable ?? events.Count);
    }

    public async Task<IpcResponse> SendRawAsync(
        IpcRequest request,
        bool isMutating = false,
        bool isLongOperation = false,
        CancellationToken cancellationToken = default)
    {
        await using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connectCts.CancelAfter(_connectTimeout);
            await client.ConnectAsync(connectCts.Token);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or SocketException or UnauthorizedAccessException ||
                                   (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new WinDuoServiceUnavailableException(
                $"WinDuoService is not running or denied access on pipe '{PipeName}'. Start WinDuoService as an Administrator (no local fallback).",
                ex);
        }

        try
        {
            using (var writeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                writeCts.CancelAfter(_ioTimeout);
                await IpcFraming.WriteMessageAsync(client, request, maxMessageBytes, writeCts.Token);
            }

            TimeSpan waitTimeout = (isLongOperation ? _longOpTimeout : _quickOpTimeout) + _ioTimeout;
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            readCts.CancelAfter(waitTimeout);
            return await IpcFraming.ReadMessageAsync<IpcResponse>(client, maxMessageBytes, readCts.Token);
        }
        catch (Exception ex) when (ex is IOException or SocketException or TimeoutException ||
                                   (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            string reason = ex is OperationCanceledException or TimeoutException
                ? $"Timed out waiting for WinDuoService response to '{request.Command}'."
                : $"Lost connection to WinDuoService while executing '{request.Command}': {ex.Message}";

            throw new WinDuoIpcCommunicationException(reason, operationOutcomeUnknown: isMutating, ex);
        }
    }

    private async Task<IpcResponse> SendAsync(
        IpcRequest request,
        bool isMutating,
        bool isLongOperation,
        CancellationToken cancellationToken)
    {
        var response = await SendRawAsync(request, isMutating, isLongOperation, cancellationToken);
        ThrowIfError(response);
        return response;
    }

    private static void ThrowIfError(IpcResponse response)
    {
        if (response.Ok)
        {
            return;
        }

        string msg = response.ErrorMessage ?? $"IPC request failed ({response.ErrorCode}).";
        throw response.ErrorCode switch
        {
            IpcErrorCode.PlatformNotSupported => new PlatformNotSupportedException(msg),
            IpcErrorCode.NotFound => new KeyNotFoundException(msg),
            IpcErrorCode.InvalidOperation => new InvalidOperationException(msg),
            IpcErrorCode.UnsupportedVersion => new IpcProtocolException(IpcErrorCode.UnsupportedVersion, msg),
            IpcErrorCode.MessageTooLarge => new IpcProtocolException(IpcErrorCode.MessageTooLarge, msg),
            IpcErrorCode.InvalidRequest => new IpcProtocolException(IpcErrorCode.InvalidRequest, msg),
            _ => new IpcProtocolException(response.ErrorCode, msg)
        };
    }
}
