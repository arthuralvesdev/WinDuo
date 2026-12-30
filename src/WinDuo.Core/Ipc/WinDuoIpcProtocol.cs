using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Serialization;
using WinDuo.Core.Domain;
using WinDuo.Core.Services;

namespace WinDuo.Core.Ipc;

public static class WinDuoIpcConstants
{
    public const int ProtocolVersion = 1;
    public const string DefaultPipeName = "WinDuo.Control.v1";
    public const int MaxMessageBytes = 256 * 1024;
    public const string PipeDirectorySddl = "D:P(A;;GA;;;SY)(A;;GA;;;BA)";

    /// <summary>Maximum time to wait when opening the named-pipe connection.</summary>
    public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Maximum time for framing I/O (reading a request or writing a response).</summary>
    public static readonly TimeSpan DefaultIoTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Maximum time for fast query operations (ping, list, status, logs, remove-profile).</summary>
    public static readonly TimeSpan DefaultQuickOperationTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Maximum time for long-running lifecycle operations (start, stop, recover — e.g. first Windows profile logon).</summary>
    public static readonly TimeSpan DefaultLongOperationTimeout = TimeSpan.FromSeconds(120);
}

public enum IpcErrorCode
{
    None = 0,
    UnsupportedVersion = 1,
    InvalidRequest = 2,
    MessageTooLarge = 3,
    NotFound = 4,
    InvalidOperation = 5,
    PlatformNotSupported = 6,
    InternalError = 7
}

/// <summary>
/// Versioned IPC control request sent from <c>WinDuo.Cli</c> to <c>WinDuo.Service</c>.
/// Credentials/passwords are never part of the IPC protocol.
/// </summary>
public sealed record IpcRequest(
    int ProtocolVersion,
    string Command,
    string? InstanceName = null,
    int? LastLogs = null);

public sealed record IpcResponse(
    int ProtocolVersion,
    bool Ok,
    IpcErrorCode ErrorCode = IpcErrorCode.None,
    string? ErrorMessage = null,
    IReadOnlyList<InstanceSummary>? Instances = null,
    InstanceSummary? Instance = null,
    SessionRuntimeInfo? Runtime = null,
    IReadOnlyList<SessionEvent>? Logs = null,
    bool LogsTruncated = false,
    int? TotalLogsAvailable = null,
    bool? Removed = null);

public sealed class IpcProtocolException : Exception
{
    public IpcErrorCode ErrorCode { get; }

    public IpcProtocolException()
    {
        ErrorCode = IpcErrorCode.InvalidRequest;
    }

    public IpcProtocolException(string message)
        : base(message)
    {
        ErrorCode = IpcErrorCode.InvalidRequest;
    }

    public IpcProtocolException(string message, Exception innerException)
        : base(message, innerException)
    {
        ErrorCode = IpcErrorCode.InvalidRequest;
    }

    public IpcProtocolException(IpcErrorCode errorCode, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
    }
}

public enum ServiceUnavailableReason
{
    /// <summary>The service control pipe was confirmed not to exist (service is stopped).</summary>
    NotRunning = 0,

    /// <summary>The service pipe rejected access due to insufficient permissions.</summary>
    AccessDenied = 1,

    /// <summary>The service pipe exists or could not be proven absent, and did not respond before timeout.</summary>
    Unresponsive = 2
}

public enum PipeEndpointState
{
    NotFound = 0,
    Exists = 1,
    AccessDenied = 2,
    Unknown = 3
}

/// <summary>
/// Probes whether a named pipe endpoint exists without mutating server state, used to distinguish
/// a provably absent service from an unresponsive/busy or access-denied service.
/// </summary>
public interface IPipeEndpointProbe
{
    PipeEndpointState Probe(string pipeName);
}

public sealed class WinDuoServiceUnavailableException : Exception
{
    public ServiceUnavailableReason Reason { get; }

    public WinDuoServiceUnavailableException()
    {
        Reason = ServiceUnavailableReason.Unresponsive;
    }

    public WinDuoServiceUnavailableException(string message)
        : base(message)
    {
        Reason = ServiceUnavailableReason.Unresponsive;
    }

    public WinDuoServiceUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
        Reason = ServiceUnavailableReason.Unresponsive;
    }

    public WinDuoServiceUnavailableException(
        ServiceUnavailableReason reason,
        string message,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Reason = reason;
    }
}

/// <summary>
/// Thrown when IPC communication fails AFTER connecting to the service (timeout or broken pipe).
/// For mutating operations (<c>start</c>, <c>stop</c>, <c>recover</c>, <c>remove-profile</c>),
/// <see cref="OperationOutcomeUnknown"/> is <c>true</c>.
/// </summary>
public sealed class WinDuoIpcCommunicationException : Exception
{
    public bool OperationOutcomeUnknown { get; }

    public WinDuoIpcCommunicationException()
    {
    }

    public WinDuoIpcCommunicationException(string message)
        : base(message)
    {
    }

    public WinDuoIpcCommunicationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public WinDuoIpcCommunicationException(string message, bool operationOutcomeUnknown, Exception? innerException = null)
        : base(message, innerException)
    {
        OperationOutcomeUnknown = operationOutcomeUnknown;
    }
}

/// <summary>
/// Control-plane client used by <c>WinDuo.Cli</c> to talk to <c>WinDuo.Service</c>.
/// </summary>
public interface IWinDuoServiceClient
{
    Task<IReadOnlyList<InstanceSummary>> ListInstancesAsync(CancellationToken cancellationToken = default);
    Task<InstanceSummary?> GetInstanceAsync(InstanceName instance, CancellationToken cancellationToken = default);
    Task<SessionRuntimeInfo> StartInstanceAsync(InstanceName instance, CancellationToken cancellationToken = default);
    Task StopInstanceAsync(InstanceName instance, CancellationToken cancellationToken = default);
    Task<SessionRuntimeInfo> RecoverInstanceAsync(InstanceName instance, CancellationToken cancellationToken = default);
    Task<bool> RemoveProfileAsync(InstanceName instance, CancellationToken cancellationToken = default);
    Task<IpcLogsResult> GetLogsAsync(string? instanceName = null, int? last = null, CancellationToken cancellationToken = default);
}

public sealed record IpcLogsResult(
    IReadOnlyList<SessionEvent> Events,
    bool Truncated = false,
    int TotalAvailable = 0);

public interface INamedPipeServerFactory
{
    NamedPipeServerStream CreateServerStream(string pipeName, int maxServerInstances, bool isFirstInstance = false);
}

public static class IpcFraming
{
    public static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    public static int MeasureSerializedBytes<T>(T payload) =>
        JsonSerializer.SerializeToUtf8Bytes(payload, SerializerOptions).Length;

    public static async Task WriteMessageAsync<T>(
        Stream stream,
        T payload,
        int maxMessageBytes = WinDuoIpcConstants.MaxMessageBytes,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(payload, SerializerOptions);
        if (json.Length == 0 || json.Length > maxMessageBytes)
        {
            throw new IpcProtocolException(
                IpcErrorCode.MessageTooLarge,
                $"Serialized IPC message size ({json.Length} bytes) exceeds limit ({maxMessageBytes} bytes).");
        }

        byte[] header = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(header, checked((uint)json.Length));

        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(json, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    public static async Task<T> ReadMessageAsync<T>(
        Stream stream,
        int maxMessageBytes = WinDuoIpcConstants.MaxMessageBytes,
        CancellationToken cancellationToken = default)
    {
        byte[] header = new byte[4];
        await ReadExactAsync(stream, header, cancellationToken);

        uint length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (length == 0)
        {
            throw new IpcProtocolException(IpcErrorCode.InvalidRequest, "Empty IPC message frame.");
        }

        if (length > (uint)maxMessageBytes)
        {
            throw new IpcProtocolException(
                IpcErrorCode.MessageTooLarge,
                $"IPC message length {length} bytes exceeds maximum allowed {maxMessageBytes} bytes.");
        }

        byte[] body = new byte[checked((int)length)];
        await ReadExactAsync(stream, body, cancellationToken);

        try
        {
            T? parsed = JsonSerializer.Deserialize<T>(body, SerializerOptions);
            return parsed ?? throw new IpcProtocolException(IpcErrorCode.InvalidRequest, "IPC payload deserialized to null.");
        }
        catch (JsonException ex)
        {
            throw new IpcProtocolException(IpcErrorCode.InvalidRequest, $"Malformed IPC JSON payload: {ex.Message}", ex);
        }
    }

    private static async Task ReadExactAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), cancellationToken);
            if (read == 0)
            {
                throw new EndOfStreamException("Unexpected end of stream while reading IPC frame.");
            }

            offset += read;
        }
    }
}
