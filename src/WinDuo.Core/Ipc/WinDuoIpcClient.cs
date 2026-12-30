using System.IO.Pipes;
using System.Net.Sockets;
using WinDuo.Core.Domain;
using WinDuo.Core.Services;

namespace WinDuo.Core.Ipc;

/// <summary>
/// Named-pipe IPC client used by <c>WinDuo.Cli</c> to send control requests to <c>WinDuo.Service</c>.
/// Fails clearly with <see cref="WinDuoServiceUnavailableException"/> if the service is not running,
/// never falling back to local execution.
/// </summary>
public sealed class WinDuoIpcClient(
    string pipeName = WinDuoIpcConstants.DefaultPipeName,
    TimeSpan? connectTimeout = null,
    TimeSpan? requestTimeout = null,
    int maxMessageBytes = WinDuoIpcConstants.MaxMessageBytes) : IWinDuoServiceClient
{
    private readonly TimeSpan _connectTimeout = connectTimeout ?? WinDuoIpcConstants.DefaultConnectTimeout;
    private readonly TimeSpan _requestTimeout = requestTimeout ?? WinDuoIpcConstants.DefaultRequestTimeout;

    public string PipeName { get; } = pipeName;

    public async Task<IReadOnlyList<InstanceSummary>> ListInstancesAsync(CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(new IpcRequest(WinDuoIpcConstants.ProtocolVersion, "list"), cancellationToken);
        return response.Instances ?? [];
    }

    public async Task<InstanceSummary?> GetInstanceAsync(InstanceName instance, CancellationToken cancellationToken = default)
    {
        var response = await SendRawAsync(
            new IpcRequest(WinDuoIpcConstants.ProtocolVersion, "status", instance.Value),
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
            cancellationToken);

        return response.Runtime ?? throw new IpcProtocolException(IpcErrorCode.InternalError, "Service returned empty runtime info on start.");
    }

    public async Task StopInstanceAsync(InstanceName instance, CancellationToken cancellationToken = default) =>
        _ = await SendAsync(new IpcRequest(WinDuoIpcConstants.ProtocolVersion, "stop", instance.Value), cancellationToken);

    public async Task<SessionRuntimeInfo> RecoverInstanceAsync(InstanceName instance, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(
            new IpcRequest(WinDuoIpcConstants.ProtocolVersion, "recover", instance.Value),
            cancellationToken);

        return response.Runtime ?? throw new IpcProtocolException(IpcErrorCode.InternalError, "Service returned empty runtime info on recover.");
    }

    public async Task<IReadOnlyList<SessionEvent>> GetLogsAsync(
        string? instanceName = null,
        int? last = null,
        CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(
            new IpcRequest(WinDuoIpcConstants.ProtocolVersion, "logs", instanceName, last),
            cancellationToken);

        return response.Logs ?? [];
    }

    public async Task<IpcResponse> SendRawAsync(IpcRequest request, CancellationToken cancellationToken = default)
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

        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        reqCts.CancelAfter(_requestTimeout);

        await IpcFraming.WriteMessageAsync(client, request, maxMessageBytes, reqCts.Token);
        return await IpcFraming.ReadMessageAsync<IpcResponse>(client, maxMessageBytes, reqCts.Token);
    }

    private async Task<IpcResponse> SendAsync(IpcRequest request, CancellationToken cancellationToken)
    {
        var response = await SendRawAsync(request, cancellationToken);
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
