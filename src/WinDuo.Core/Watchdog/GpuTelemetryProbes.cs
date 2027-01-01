using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;

namespace WinDuo.Core.Watchdog;

/// <summary>Single PDH formatted counter instance and its numeric value.</summary>
public sealed record PdhCounterSample(string InstanceName, double Value);

/// <summary>Per-process GPU telemetry sampled from PDH/DXGI. Null fields mean unreadable/unknown.</summary>
public sealed record ProcessGpuSnapshot(
    string? AdapterLuid,
    double? GpuUtilizationPercent,
    long? AllocatedVramMb,
    bool? EncoderSessionActive,
    string? DiagnosticNote = null);

/// <summary>Per-instance Moonlight/Sunshine client telemetry. Null fields mean unreadable/unknown.</summary>
public sealed record SunshineClientSnapshot(
    bool? ClientConnected,
    bool? CaptureStalledOrBlackFrame,
    string? DiagnosticNote = null);

public interface IProcessGpuTelemetrySource
{
    Task<ProcessGpuSnapshot> SampleProcessGpuAsync(int processId, CancellationToken cancellationToken = default);
}

public interface ISunshineClientTelemetrySource
{
    Task<SunshineClientSnapshot> SampleClientAsync(SessionRuntimeInfo session, CancellationToken cancellationToken = default);
}

/// <summary>
/// Pure parser for Windows PDH GPU Engine and GPU Process Memory counter arrays (#3).
/// Preserves <c>null</c> for any counter family that failed to read (never invents 0 or false).
/// </summary>
public static partial class PdhGpuCounterParser
{
    private const double EncoderActiveThresholdPercent = 0.1;

    [GeneratedRegex(@"^pid_(\d+)_luid_(0x[0-9A-Fa-f]+)_(0x[0-9A-Fa-f]+)_phys_\d+_eng_\d+_engtype_(.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex EngineInstanceRegex();

    [GeneratedRegex(@"^pid_(\d+)_luid_(0x[0-9A-Fa-f]+)_(0x[0-9A-Fa-f]+)_phys_\d+", RegexOptions.CultureInvariant)]
    private static partial Regex MemoryInstanceRegex();

    public static ProcessGpuSnapshot ParseProcessMetrics(
        int targetProcessId,
        IReadOnlyList<PdhCounterSample>? engineSamples,
        IReadOnlyList<PdhCounterSample>? memorySamples)
    {
        double? gpuUtil = null;
        bool? encoderActive = null;
        long? vramMb = null;
        string? bestLuid = null;
        double bestLuidWeight = -1.0;

        if (engineSamples is not null)
        {
            double totalUtil = 0.0;
            bool anyEncodeActive = false;

            foreach (var sample in engineSamples)
            {
                if (double.IsNaN(sample.Value) || double.IsInfinity(sample.Value) || sample.Value < 0)
                {
                    continue;
                }

                var match = EngineInstanceRegex().Match(sample.InstanceName);
                if (!match.Success ||
                    !int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid) ||
                    pid != targetProcessId)
                {
                    continue;
                }

                string luid = FormatLuid(match.Groups[2].Value, match.Groups[3].Value);
                string engType = match.Groups[4].Value;

                totalUtil += sample.Value;
                if (sample.Value > bestLuidWeight)
                {
                    bestLuidWeight = sample.Value;
                    bestLuid = luid;
                }

                if (IsVideoEncodeEngine(engType) && sample.Value >= EncoderActiveThresholdPercent)
                {
                    anyEncodeActive = true;
                }
            }

            gpuUtil = Math.Round(Math.Clamp(totalUtil, 0.0, 100.0), 2);
            encoderActive = anyEncodeActive;
        }

        if (memorySamples is not null)
        {
            double totalBytes = 0.0;
            double bestVramBytes = -1.0;

            foreach (var sample in memorySamples)
            {
                if (double.IsNaN(sample.Value) || double.IsInfinity(sample.Value) || sample.Value < 0)
                {
                    continue;
                }

                var match = MemoryInstanceRegex().Match(sample.InstanceName);
                if (!match.Success ||
                    !int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid) ||
                    pid != targetProcessId)
                {
                    continue;
                }

                totalBytes += sample.Value;
                if (sample.Value > bestVramBytes)
                {
                    bestVramBytes = sample.Value;
                    if (bestLuid is null)
                    {
                        bestLuid = FormatLuid(match.Groups[2].Value, match.Groups[3].Value);
                    }
                }
            }

            vramMb = (long)Math.Round(totalBytes / (1024.0 * 1024.0));
        }

        string note = (engineSamples, memorySamples) switch
        {
            (not null, not null) => "PDH GPU engine and dedicated VRAM counters sampled.",
            (not null, null) => "PDH GPU engine counters sampled; dedicated VRAM counter unavailable.",
            (null, not null) => "PDH dedicated VRAM counter sampled; GPU engine counters unavailable.",
            (null, null) => "PDH GPU engine and VRAM counters unavailable."
        };

        return new ProcessGpuSnapshot(
            AdapterLuid: bestLuid,
            GpuUtilizationPercent: gpuUtil,
            AllocatedVramMb: vramMb,
            EncoderSessionActive: encoderActive,
            DiagnosticNote: note);
    }

    private static bool IsVideoEncodeEngine(string engType) =>
        engType.Contains("VideoEncode", StringComparison.OrdinalIgnoreCase) ||
        engType.Contains("VideoCodec", StringComparison.OrdinalIgnoreCase);

    private static string FormatLuid(string highHex, string lowHex) =>
        $"{highHex.ToUpperInvariant().Replace("0X", "0x", StringComparison.Ordinal)}-{lowHex.ToUpperInvariant().Replace("0X", "0x", StringComparison.Ordinal)}";
}

/// <summary>
/// Pure parser for a WinDuo-managed Sunshine instance's <c>sunshine.log</c> (#3).
/// Ignores lines before the most recent Sunshine startup banner so stale logs from earlier runs
/// never poison the current session's client connection state.
/// </summary>
public static class SunshineLogTelemetryParser
{
    private static readonly string[] StartupMarkers =
    [
        "Sunshine version:",
        "Configuration UI available",
        "Info: Sunshine version"
    ];

    private static readonly string[] ClientConnectedMarkers =
    [
        "CLIENT CONNECTED",
        "Starting streaming",
        "New streaming session",
        "RTSP: Connected"
    ];

    private static readonly string[] ClientDisconnectedMarkers =
    [
        "CLIENT DISCONNECTED",
        "Session ended",
        "Terminating streaming",
        "RTSP: Disconnected",
        "Client disconnected"
    ];

    public static SunshineClientSnapshot ParseClientStatus(IReadOnlyList<string>? lines)
    {
        if (lines is null || lines.Count == 0)
        {
            return new SunshineClientSnapshot(
                ClientConnected: null,
                CaptureStalledOrBlackFrame: null,
                DiagnosticNote: "Sunshine log is empty or unreadable.");
        }

        int startIndex = 0;
        bool sawStartup = false;
        for (int i = lines.Count - 1; i >= 0; i--)
        {
            if (ContainsAny(lines[i], StartupMarkers))
            {
                startIndex = i;
                sawStartup = true;
                break;
            }
        }

        bool? clientConnected = sawStartup ? false : null;
        for (int i = startIndex; i < lines.Count; i++)
        {
            string line = lines[i];
            if (ContainsAny(line, ClientDisconnectedMarkers))
            {
                clientConnected = false;
            }
            else if (ContainsAny(line, ClientConnectedMarkers))
            {
                clientConnected = true;
            }
        }

        string note = clientConnected switch
        {
            true => "Sunshine log indicates an active Moonlight client connection.",
            false => "Sunshine log indicates no Moonlight client currently connected.",
            null => "Sunshine log contained no recognizable startup or client session markers."
        };

        // CaptureStalledOrBlackFrame remains null unless a dedicated, reliable capture-frame source exists.
        return new SunshineClientSnapshot(
            ClientConnected: clientConnected,
            CaptureStalledOrBlackFrame: null,
            DiagnosticNote: note);
    }

    private static bool ContainsAny(string line, string[] markers)
    {
        foreach (string marker in markers)
        {
            if (line.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Reads the tail of a WinDuo-managed instance's <c>sunshine.log</c> without locking Sunshine's writer.
/// Returns <c>ClientConnected = null</c> when the log cannot be read (never invents false).
/// </summary>
public sealed class SunshineLogFileClientProbe(string? streamingHostConfigRoot, int maxTailBytes = 128 * 1024)
    : ISunshineClientTelemetrySource
{
    public async Task<SunshineClientSnapshot> SampleClientAsync(
        SessionRuntimeInfo session,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);

        if (string.IsNullOrWhiteSpace(streamingHostConfigRoot))
        {
            return new SunshineClientSnapshot(
                ClientConnected: null,
                CaptureStalledOrBlackFrame: null,
                DiagnosticNote: "Sunshine config root is not configured for client log probing.");
        }

        string logPath = Path.Combine(streamingHostConfigRoot, session.InstanceName, "sunshine.log");
        if (!File.Exists(logPath))
        {
            return new SunshineClientSnapshot(
                ClientConnected: null,
                CaptureStalledOrBlackFrame: null,
                DiagnosticNote: $"Sunshine log not found at '{logPath}'.");
        }

        try
        {
            await using var stream = new FileStream(
                logPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);

            if (stream.Length > maxTailBytes)
            {
                stream.Seek(-maxTailBytes, SeekOrigin.End);
            }

            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string content = await reader.ReadToEndAsync(cancellationToken);
            string[] lines = content.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            return SunshineLogTelemetryParser.ParseClientStatus(lines);
        }
        catch (IOException ex)
        {
            return new SunshineClientSnapshot(
                ClientConnected: null,
                CaptureStalledOrBlackFrame: null,
                DiagnosticNote: $"Could not read Sunshine log: {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            return new SunshineClientSnapshot(
                ClientConnected: null,
                CaptureStalledOrBlackFrame: null,
                DiagnosticNote: $"Access denied reading Sunshine log: {ex.Message}");
        }
    }
}

/// <summary>
/// Combines process verification, PDH GPU telemetry, and Sunshine client telemetry into a
/// <see cref="GpuSessionTelemetry"/> snapshot, accurately computing <see cref="TelemetryProbeStatus"/>.
/// </summary>
public static class GpuTelemetryAssembler
{
    public static GpuSessionTelemetry Assemble(
        SessionRuntimeInfo session,
        bool processVerifiedInSession,
        ProcessGpuSnapshot? gpuSnapshot,
        SunshineClientSnapshot? clientSnapshot,
        DateTimeOffset sampledAtUtc,
        string processNote)
    {
        ArgumentNullException.ThrowIfNull(session);

        if (!processVerifiedInSession)
        {
            return new GpuSessionTelemetry(
                InstanceName: session.InstanceName,
                WindowsSessionId: session.WindowsSessionId,
                ProbeStatus: TelemetryProbeStatus.Unavailable,
                AdapterLuid: null,
                GpuUtilizationPercent: null,
                AllocatedVramMb: null,
                EncoderSessionActive: null,
                ClientConnected: null,
                CaptureStalledOrBlackFrame: null,
                SampledAtUtc: sampledAtUtc,
                DiagnosticNote: processNote);
        }

        double? gpuUtil = gpuSnapshot?.GpuUtilizationPercent;
        long? vramMb = gpuSnapshot?.AllocatedVramMb;
        bool? encoderActive = gpuSnapshot?.EncoderSessionActive;
        bool? clientConnected = clientSnapshot?.ClientConnected;
        bool? captureStalled = clientSnapshot?.CaptureStalledOrBlackFrame;

        bool allCoreAvailable = gpuUtil.HasValue && vramMb.HasValue && encoderActive.HasValue && clientConnected.HasValue;
        bool anyAvailable = gpuUtil.HasValue || vramMb.HasValue || encoderActive.HasValue || clientConnected.HasValue;

        var status = allCoreAvailable
            ? TelemetryProbeStatus.Available
            : (anyAvailable ? TelemetryProbeStatus.Partial : TelemetryProbeStatus.Unavailable);

        var notes = new List<string> { processNote };
        if (!string.IsNullOrWhiteSpace(gpuSnapshot?.DiagnosticNote))
        {
            notes.Add(gpuSnapshot.DiagnosticNote);
        }

        if (!string.IsNullOrWhiteSpace(clientSnapshot?.DiagnosticNote))
        {
            notes.Add(clientSnapshot.DiagnosticNote);
        }

        return new GpuSessionTelemetry(
            InstanceName: session.InstanceName,
            WindowsSessionId: session.WindowsSessionId,
            ProbeStatus: status,
            AdapterLuid: gpuSnapshot?.AdapterLuid,
            GpuUtilizationPercent: gpuUtil,
            AllocatedVramMb: vramMb,
            EncoderSessionActive: encoderActive,
            ClientConnected: clientConnected,
            CaptureStalledOrBlackFrame: captureStalled,
            SampledAtUtc: sampledAtUtc,
            DiagnosticNote: string.Join(" ", notes));
    }
}
