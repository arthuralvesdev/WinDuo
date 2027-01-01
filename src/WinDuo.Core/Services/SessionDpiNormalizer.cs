using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;

namespace WinDuo.Core.Services;

/// <summary>
/// Platform backend for per-session DPI inspection and mutation (#4).
/// Implemented on Windows against WTS and <c>HKU\&lt;SID&gt;</c> and faked in Linux unit tests.
/// </summary>
public interface ISessionDpiBackend
{
    string? QuerySessionAccountName(int windowsSessionId);
    int? QuerySessionDpiPercent(int windowsSessionId);
    bool TryApplySessionDpi(int windowsSessionId, int dpiPixels, out string? error);
}

/// <summary>
/// Enforces safe, verified per-session DPI normalization (#4, regression guard #154):
/// <list type="bullet">
/// <item>Strictly refuses any session that does not belong to a WinDuo-managed <c>winduo-*</c> account (primary user DPI is never modified).</item>
/// <item>Rejects unsupported DPI targets before writing.</item>
/// <item>Always re-reads the session DPI after applying and reports <see cref="DpiNormalizationOutcome.Applied"/> ONLY when the re-read matches the target.</item>
/// </list>
/// </summary>
public static class SessionDpiNormalizer
{
    public static int DpiPercentToPixels(int dpiScalePercent) =>
        (int)Math.Round(dpiScalePercent * 96.0 / 100.0);

    public static DpiNormalizationResult Normalize(
        ISessionDpiBackend backend,
        int windowsSessionId,
        int targetDpiScalePercent)
    {
        ArgumentNullException.ThrowIfNull(backend);

        if (windowsSessionId <= 0)
        {
            return new DpiNormalizationResult(
                DpiNormalizationOutcome.Failed,
                $"Refusing DPI normalization for invalid or non-interactive session {windowsSessionId}.");
        }

        if (!DpiNormalizationPolicy.SupportedDpiLevels.Contains(targetDpiScalePercent))
        {
            return new DpiNormalizationResult(
                DpiNormalizationOutcome.Failed,
                $"Unsupported DPI target {targetDpiScalePercent}%; supported levels are {string.Join(", ", DpiNormalizationPolicy.SupportedDpiLevels)}%.");
        }

        string? accountName = backend.QuerySessionAccountName(windowsSessionId);
        if (string.IsNullOrWhiteSpace(accountName) || !InstanceName.TryParse(accountName, out _, out _))
        {
            return new DpiNormalizationResult(
                DpiNormalizationOutcome.Failed,
                $"Refusing DPI normalization for session {windowsSessionId} (account '{accountName ?? "<unknown>"}'): only WinDuo-managed 'winduo-*' sessions may be modified.");
        }

        int targetPixels = DpiPercentToPixels(targetDpiScalePercent);
        if (!backend.TryApplySessionDpi(windowsSessionId, targetPixels, out string? applyError))
        {
            return new DpiNormalizationResult(
                DpiNormalizationOutcome.Failed,
                $"Failed to apply {targetDpiScalePercent}% ({targetPixels} DPI) to session {windowsSessionId} ('{accountName}'): {applyError ?? "unknown error"}.");
        }

        int? verifiedPercent = backend.QuerySessionDpiPercent(windowsSessionId);
        if (verifiedPercent is null)
        {
            return new DpiNormalizationResult(
                DpiNormalizationOutcome.Failed,
                $"Applied {targetDpiScalePercent}% to session {windowsSessionId} ('{accountName}'), but DPI could not be re-read to confirm success.");
        }

        if (verifiedPercent.Value != targetDpiScalePercent)
        {
            return new DpiNormalizationResult(
                DpiNormalizationOutcome.Failed,
                $"DPI verification mismatch for session {windowsSessionId} ('{accountName}'): expected {targetDpiScalePercent}%, observed {verifiedPercent.Value}%.");
        }

        return new DpiNormalizationResult(
            DpiNormalizationOutcome.Applied,
            $"Verified session {windowsSessionId} ('{accountName}') DPI at {verifiedPercent.Value}% ({targetPixels} DPI).");
    }
}
