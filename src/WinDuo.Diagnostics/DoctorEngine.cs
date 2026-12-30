using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;

namespace WinDuo.Diagnostics;

/// <summary>
/// Executes WinDuo Doctor checks, automatically separating cross-platform checks from
/// Windows-only checks so non-Windows hosts skip Windows checks cleanly instead of faking them.
/// </summary>
public sealed class DoctorEngine(IEnumerable<IDiagnosticCheck> checks, TimeProvider? timeProvider = null)
{
    private readonly List<IDiagnosticCheck> _checks = checks.ToList();
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    public static DoctorEngine CreateDefault(TimeProvider? timeProvider = null) => new(
    [
        new RuntimeEnvironmentCheck(),
        new ConfigurationValidityCheck(),
        new PortAvailabilityCheck(),
        new DpiPolicyCheck(),
        new AntiCheatGuardCheck(),
        new MultiRdpCheck(),
        new GpuTopologyCheck(),
        new DisplayHostCheck(),
        new AudioCapabilitiesCheck(),
        new DependenciesCheck(),
        new UacAndLockPolicyCheck()
    ], timeProvider);

    public async Task<DiagnosticReport> RunAsync(
        WinDuoConfiguration configuration,
        IHostProbe probe,
        string sunshineExecutablePath,
        string slimFreeRdpExecutablePath,
        CancellationToken cancellationToken = default)
    {
        var capabilities = await probe.ProbeAsync(cancellationToken);
        var context = new DiagnosticContext(
            capabilities,
            configuration,
            probe,
            sunshineExecutablePath,
            slimFreeRdpExecutablePath);

        var results = new List<DiagnosticCheckResult>(_checks.Count);
        foreach (var check in _checks)
        {
            if (check.Scope == CheckExecutionScope.WindowsOnly && !capabilities.IsWindows)
            {
                results.Add(new DiagnosticCheckResult(
                    Id: check.Id,
                    Category: check.Category,
                    Title: check.Title,
                    Scope: check.Scope,
                    Severity: DiagnosticSeverity.Skipped,
                    Summary: "Skipped on non-Windows host (requires Windows 11).",
                    Remediation: "Run 'winduo doctor' or 'scripts/diagnose-host.ps1' on Windows 11."));
                continue;
            }

            results.Add(await check.EvaluateAsync(context, cancellationToken));
        }

        return new DiagnosticReport(
            GeneratedAtUtc: _time.GetUtcNow(),
            HostOperatingSystem: capabilities.OperatingSystem,
            IsWindowsHost: capabilities.IsWindows,
            Results: results);
    }
}

public static class DoctorReportFormatter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string Format(DiagnosticReport report, string format) =>
        format.ToLowerInvariant() switch
        {
            "json" => JsonSerializer.Serialize(report, JsonOptions),
            "markdown" or "md" => FormatMarkdown(report),
            _ => FormatText(report)
        };

    public static string FormatText(DiagnosticReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("WinDuo Doctor Report");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Generated: {report.GeneratedAtUtc:O}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Host OS:   {report.HostOperatingSystem} (Windows={report.IsWindowsHost})");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Summary:   Pass={report.PassedCount} Info={report.InfoCount} Warn={report.WarningCount} Fail={report.FailedCount} Unknown={report.UnknownCount} Skipped={report.SkippedCount}");
        sb.AppendLine();

        foreach (var r in report.Results)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"[{r.Severity.ToString().ToUpperInvariant(),-7}] {r.Id} ({r.Scope}) {r.Title}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"          {r.Summary}");
            if (!string.IsNullOrWhiteSpace(r.Remediation))
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"          Action: {r.Remediation}");
            }

            if (r.Details is not null)
            {
                foreach (string d in r.Details)
                {
                    sb.AppendLine(CultureInfo.InvariantCulture, $"          - {d}");
                }
            }
        }

        return sb.ToString();
    }

    public static string FormatMarkdown(DiagnosticReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# WinDuo Doctor Report");
        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Generated:** `{report.GeneratedAtUtc:O}`");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Host OS:** `{report.HostOperatingSystem}` (Windows: `{report.IsWindowsHost}`)");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Totals:** Pass `{report.PassedCount}` | Info `{report.InfoCount}` | Warning `{report.WarningCount}` | Fail `{report.FailedCount}` | Unknown `{report.UnknownCount}` | Skipped `{report.SkippedCount}`");
        sb.AppendLine();
        sb.AppendLine("| Severity | ID | Scope | Check | Summary |");
        sb.AppendLine("|---|---|---|---|---|");
        foreach (var r in report.Results)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"| {r.Severity} | `{r.Id}` | {r.Scope} | {r.Title} | {r.Summary} |");
        }

        return sb.ToString();
    }
}
