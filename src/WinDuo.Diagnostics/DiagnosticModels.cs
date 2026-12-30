using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;

namespace WinDuo.Diagnostics;

public enum CheckExecutionScope
{
    CrossPlatform = 0,
    WindowsOnly = 1
}

public enum DiagnosticSeverity
{
    Pass = 0,
    Info = 1,
    Warning = 2,
    Fail = 3,
    Skipped = 4,
    Unknown = 5
}

public sealed record DiagnosticContext(
    HostCapabilities Capabilities,
    WinDuoConfiguration Configuration,
    IHostProbe Probe,
    string SunshineExecutablePath,
    string SlimFreeRdpExecutablePath);

public sealed record DiagnosticCheckResult(
    string Id,
    string Category,
    string Title,
    CheckExecutionScope Scope,
    DiagnosticSeverity Severity,
    string Summary,
    string? Remediation = null,
    IReadOnlyList<string>? Details = null);

public sealed record DiagnosticReport(
    DateTimeOffset GeneratedAtUtc,
    string HostOperatingSystem,
    bool IsWindowsHost,
    IReadOnlyList<DiagnosticCheckResult> Results)
{
    public int PassedCount => Results.Count(r => r.Severity == DiagnosticSeverity.Pass);
    public int InfoCount => Results.Count(r => r.Severity == DiagnosticSeverity.Info);
    public int WarningCount => Results.Count(r => r.Severity == DiagnosticSeverity.Warning);
    public int FailedCount => Results.Count(r => r.Severity == DiagnosticSeverity.Fail);
    public int SkippedCount => Results.Count(r => r.Severity == DiagnosticSeverity.Skipped);
    public int UnknownCount => Results.Count(r => r.Severity == DiagnosticSeverity.Unknown);
    public bool HasFailures => FailedCount > 0;
}

public interface IDiagnosticCheck
{
    string Id { get; }
    string Category { get; }
    string Title { get; }
    CheckExecutionScope Scope { get; }
    Task<DiagnosticCheckResult> EvaluateAsync(DiagnosticContext context, CancellationToken cancellationToken = default);
}
