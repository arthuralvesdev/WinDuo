using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;
using WinDuo.Core.Ipc;
using WinDuo.Core.Services;

namespace WinDuo.Cli;

/// <summary>
/// Testable command-line front-end for WinDuo.
/// Lifecycle and runtime queries (<c>start</c>, <c>stop</c>, <c>status</c>, <c>list</c>,
/// <c>recover</c>, <c>logs</c>) go exclusively through <see cref="IWinDuoServiceClient"/> (no local
/// fallback). <c>config</c> and <c>doctor</c> execute locally.
/// </summary>
public sealed class CliApplication(
    IWinDuoServiceClient serviceClient,
    IConfigurationStore configStore,
    TextWriter stdout,
    TextWriter stderr,
    Func<string[], CancellationToken, Task<int>>? doctorHandler = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    public async Task<int> RunAsync(string[] args, CancellationToken cancellationToken = default)
    {
        if (args.Length == 0 || args[0] is "help" or "--help" or "-h")
        {
            WriteHelp();
            return 0;
        }

        string command = args[0].ToLowerInvariant();
        string[] rest = args.Length > 1 ? args[1..] : [];

        try
        {
            return command switch
            {
                "version" or "--version" => WriteVersion(),
                "list" => await ListAsync(cancellationToken),
                "status" => await StatusAsync(rest, cancellationToken),
                "start" => await StartAsync(rest, cancellationToken),
                "stop" => await StopAsync(rest, cancellationToken),
                "recover" => await RecoverAsync(rest, cancellationToken),
                "config" => await ConfigAsync(rest, cancellationToken),
                "logs" => await LogsAsync(rest, cancellationToken),
                "doctor" => await DoctorAsync(rest, cancellationToken),
                _ => WriteUsageError($"Unknown command '{args[0]}'.")
            };
        }
        catch (WinDuoServiceUnavailableException ex)
        {
            switch (ex.Reason)
            {
                case ServiceUnavailableReason.AccessDenied:
                    stderr.WriteLine($"Access denied: {ex.Message}");
                    return 5;
                case ServiceUnavailableReason.Unresponsive:
                    stderr.WriteLine($"Service unresponsive: {ex.Message}");
                    return 4;
                default:
                    stderr.WriteLine($"Service unavailable: {ex.Message}");
                    return 3;
            }
        }
        catch (WinDuoIpcCommunicationException ex)
        {
            stderr.WriteLine($"IPC communication error: {ex.Message}");
            if (ex.OperationOutcomeUnknown)
            {
                stderr.WriteLine("Warning: the service may still have processed or be processing this command. Check 'winduo status' before retrying.");
            }

            return 4;
        }
        catch (PlatformNotSupportedException ex)
        {
            stderr.WriteLine($"Platform not supported: {ex.Message}");
            return 2;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException or SessionStartException or IpcProtocolException)
        {
            stderr.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }

    private int WriteVersion()
    {
        string version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.1.0";
        stdout.WriteLine($"winduo {version}");
        return 0;
    }

    private void WriteHelp()
    {
        stdout.WriteLine("WinDuo CLI - Windows multi-session gaming orchestrator");
        stdout.WriteLine();
        stdout.WriteLine("Usage: winduo <command> [arguments]");
        stdout.WriteLine();
        stdout.WriteLine("Service commands (require running WinDuoService via named pipe):");
        stdout.WriteLine("  list                            List configured winduo-* instances and states");
        stdout.WriteLine("  status [instance]               Show detailed status for one or all instances");
        stdout.WriteLine("  start <instance>                Start a winduo-* session");
        stdout.WriteLine("  stop <instance>                 Stop a running winduo-* session");
        stdout.WriteLine("  recover <instance>              Restart/recover a degraded or faulted session");
        stdout.WriteLine("  logs [instance] [--last N]      Show recent orchestration events");
        stdout.WriteLine();
        stdout.WriteLine("Local commands:");
        stdout.WriteLine("  config show|init|add-profile|remove-profile");
        stdout.WriteLine("  doctor [--format text|markdown|json]");
        stdout.WriteLine("  version                         Print CLI version");
    }

    private int WriteUsageError(string message)
    {
        stderr.WriteLine(message);
        stderr.WriteLine("Run 'winduo --help' for usage.");
        return 1;
    }

    private async Task<int> ListAsync(CancellationToken cancellationToken)
    {
        var items = await serviceClient.ListInstancesAsync(cancellationToken);
        if (items.Count == 0)
        {
            stdout.WriteLine("No instances configured.");
            return 0;
        }

        stdout.WriteLine("INSTANCE             STATE       SESSION  LOOPBACK    SUNSHINE_PORT  DISPLAY");
        foreach (var item in items)
        {
            string state = item.Runtime?.State.ToString() ?? SessionState.Stopped.ToString();
            string sid = item.Runtime?.WindowsSessionId?.ToString(CultureInfo.InvariantCulture) ?? "-";
            string ip = item.Runtime?.Network?.LoopbackAddress ?? "-";
            string port = item.Runtime?.Network?.SunshineBasePort.ToString(CultureInfo.InvariantCulture) ?? "-";
            var d = item.Profile.Display;
            string disp = $"{d.Width}x{d.Height}@{d.RefreshRateHz}Hz {d.DpiScalePercent}% {d.ColorMode}";
            stdout.WriteLine($"{item.InstanceName,-20} {state,-11} {sid,-8} {ip,-11} {port,-14} {disp}");
        }

        return 0;
    }

    private async Task<int> StatusAsync(string[] args, CancellationToken cancellationToken)
    {
        if (args.Length == 0)
        {
            return await ListAsync(cancellationToken);
        }

        var name = InstanceName.Parse(args[0]);
        var item = await serviceClient.GetInstanceAsync(name, cancellationToken)
            ?? throw new KeyNotFoundException($"Unknown instance '{name}'.");

        stdout.WriteLine($"Instance:    {item.InstanceName}");
        stdout.WriteLine($"Account:     {item.Profile.WindowsAccountName}");
        stdout.WriteLine($"State:       {item.Runtime?.State ?? SessionState.Stopped}");
        stdout.WriteLine($"Session ID:  {item.Runtime?.WindowsSessionId?.ToString(CultureInfo.InvariantCulture) ?? "-"}");
        stdout.WriteLine($"Loopback:    {item.Runtime?.Network?.LoopbackAddress ?? "-"}");
        stdout.WriteLine($"Base Port:   {item.Runtime?.Network?.SunshineBasePort.ToString(CultureInfo.InvariantCulture) ?? "-"}");
        stdout.WriteLine($"Desktop:     {item.Runtime?.DesktopAccess.ToString() ?? "-"}");
        string dpiText = item.Runtime is null
            ? "-"
            : (item.Runtime.ActiveDpiScalePercent is int pct ? $"{pct}%" : "unknown");
        stdout.WriteLine($"Active DPI:  {dpiText}");
        if (!string.IsNullOrWhiteSpace(item.Runtime?.LastError))
        {
            stdout.WriteLine($"Last Error:  {item.Runtime.LastError}");
        }

        return 0;
    }

    private async Task<int> StartAsync(string[] args, CancellationToken cancellationToken)
    {
        if (args.Length < 1)
        {
            return WriteUsageError("Missing required <instance> argument for 'start'.");
        }

        var name = InstanceName.Parse(args[0]);
        var info = await serviceClient.StartInstanceAsync(name, cancellationToken);
        stdout.WriteLine($"Started '{info.InstanceName}' (session {info.WindowsSessionId}, {info.Network?.LoopbackAddress}, port {info.Network?.SunshineBasePort}).");
        return 0;
    }

    private async Task<int> StopAsync(string[] args, CancellationToken cancellationToken)
    {
        if (args.Length < 1)
        {
            return WriteUsageError("Missing required <instance> argument for 'stop'.");
        }

        var name = InstanceName.Parse(args[0]);
        await serviceClient.StopInstanceAsync(name, cancellationToken);
        stdout.WriteLine($"Stopped '{name}'.");
        return 0;
    }

    private async Task<int> RecoverAsync(string[] args, CancellationToken cancellationToken)
    {
        if (args.Length < 1)
        {
            return WriteUsageError("Missing required <instance> argument for 'recover'.");
        }

        var name = InstanceName.Parse(args[0]);
        var info = await serviceClient.RecoverInstanceAsync(name, cancellationToken);
        stdout.WriteLine($"Recovered '{info.InstanceName}' -> {info.State} (session {info.WindowsSessionId}).");
        return 0;
    }

    private async Task<int> ConfigAsync(string[] args, CancellationToken cancellationToken)
    {
        if (args.Length == 0)
        {
            return WriteUsageError("Missing config subcommand: show | init | add-profile | remove-profile.");
        }

        string sub = args[0].ToLowerInvariant();
        switch (sub)
        {
            case "init":
                {
                    var config = await configStore.LoadAsync(cancellationToken);
                    stdout.WriteLine($"Configuration ready ({config.Profiles.Count} profile(s), schema v{config.SchemaVersion}).");
                    return 0;
                }
            case "show":
                {
                    var config = await configStore.LoadAsync(cancellationToken);
                    stdout.WriteLine(JsonSerializer.Serialize(config, JsonOptions));
                    return 0;
                }
            case "add-profile":
                {
                    if (args.Length < 2)
                    {
                        return WriteUsageError("Usage: winduo config add-profile <winduo-name>");
                    }

                    var name = InstanceName.Parse(args[1]);
                    var config = await configStore.LoadAsync(cancellationToken);
                    if (config.Profiles.Any(p => string.Equals(p.Name, name.Value, StringComparison.OrdinalIgnoreCase)))
                    {
                        throw new InvalidOperationException($"Profile '{name.Value}' already exists.");
                    }

                    var profile = new SessionProfile(
                        Name: name.Value,
                        WindowsAccountName: name.Value,
                        Display: DisplayProfile.PoCBaseline,
                        Audio: new AudioProfile(),
                        Gpu: new GpuSelection(),
                        CpuAffinity: new CpuAffinitySpec());

                    var updated = config.Profiles.Concat([profile]).ToList();
                    await configStore.SaveAsync(config with { Profiles = updated }, cancellationToken);
                    stdout.WriteLine($"Added profile '{name.Value}'.");
                    return 0;
                }
            case "remove-profile":
                {
                    if (args.Length < 2)
                    {
                        return WriteUsageError("Usage: winduo config remove-profile <winduo-name>");
                    }

                    var name = InstanceName.Parse(args[1]);
                    bool removed;
                    try
                    {
                        // When WinDuoService is running, removal goes through the service so active sessions are protected.
                        removed = await serviceClient.RemoveProfileAsync(name, cancellationToken);
                    }
                    catch (WinDuoServiceUnavailableException ex) when (ex.Reason == ServiceUnavailableReason.NotRunning)
                    {
                        // Service is provably not running: safe to edit local configuration directly.
                        var config = await configStore.LoadAsync(cancellationToken);
                        var remaining = config.Profiles
                            .Where(p => !string.Equals(p.Name, name.Value, StringComparison.OrdinalIgnoreCase))
                            .ToList();

                        removed = remaining.Count != config.Profiles.Count;
                        if (removed)
                        {
                            await configStore.SaveAsync(config with { Profiles = remaining }, cancellationToken);
                        }
                    }

                    if (!removed)
                    {
                        stderr.WriteLine($"Profile '{name.Value}' not found.");
                        return 1;
                    }

                    stdout.WriteLine($"Removed profile '{name.Value}'.");
                    return 0;
                }
            default:
                return WriteUsageError($"Unknown config subcommand '{args[0]}'.");
        }
    }

    private async Task<int> LogsAsync(string[] args, CancellationToken cancellationToken)
    {
        string? instance = null;
        int last = 50;

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--last" && i + 1 < args.Length && int.TryParse(args[i + 1], CultureInfo.InvariantCulture, out int n) && n > 0)
            {
                last = n;
                i++;
            }
            else if (!args[i].StartsWith('-'))
            {
                instance = args[i];
            }
        }

        var result = await serviceClient.GetLogsAsync(instance, last, cancellationToken);
        if (result.Events.Count == 0)
        {
            stdout.WriteLine("No log events recorded.");
            return 0;
        }

        if (result.Truncated)
        {
            stderr.WriteLine($"Note: log response truncated to the {result.Events.Count} most recent event(s) out of {result.TotalAvailable} to stay within the IPC size limit.");
        }

        foreach (var e in result.Events)
        {
            stdout.WriteLine($"{e.TimestampUtc:O} [{e.Level}] ({e.InstanceName}) {e.Message}");
        }

        return 0;
    }

    private Task<int> DoctorAsync(string[] args, CancellationToken cancellationToken)
    {
        if (doctorHandler is null)
        {
            stderr.WriteLine("WinDuo Doctor is not wired in this build.");
            return Task.FromResult(1);
        }

        return doctorHandler(args, cancellationToken);
    }
}
