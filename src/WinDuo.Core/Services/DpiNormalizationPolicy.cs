using WinDuo.Core.Domain;

namespace WinDuo.Core.Services;

public sealed record DpiEvaluationResult(
    int TargetDpiScalePercent,
    bool RequiresNormalization,
    bool HighRiskForBlackScreen,
    string Reason);

/// <summary>
/// Regression safeguard for OpenStreamMultiSeat #154 (black screen at 150%/200% desktop scaling).
/// Enforces 100% DPI normalization on session creation/reconnection when configured and warns on risky scaling.
/// </summary>
public static class DpiNormalizationPolicy
{
    public const int SafeBaselineDpiPercent = 100;
    public static readonly int[] SupportedDpiLevels = [100, 125, 150, 175, 200];

    public static DpiEvaluationResult Evaluate(SessionProfile profile, int observedDpiScalePercent)
    {
        int desired = profile.NormalizeDpiOnStart
            ? SafeBaselineDpiPercent
            : NormalizeSupportedLevel(profile.Display.DpiScalePercent);

        bool highRisk = observedDpiScalePercent >= 150 || (!profile.NormalizeDpiOnStart && desired >= 150);

        if (observedDpiScalePercent != desired)
        {
            return new DpiEvaluationResult(
                TargetDpiScalePercent: desired,
                RequiresNormalization: true,
                HighRiskForBlackScreen: highRisk,
                Reason: $"Observed DPI {observedDpiScalePercent}% differs from safe target {desired}% (regression guard #154).");
        }

        if (highRisk)
        {
            return new DpiEvaluationResult(
                TargetDpiScalePercent: desired,
                RequiresNormalization: false,
                HighRiskForBlackScreen: true,
                Reason: $"DPI {observedDpiScalePercent}% is >=150% and may trigger black-screen capture failure (#154); 100% is strongly recommended.");
        }

        return new DpiEvaluationResult(
            TargetDpiScalePercent: desired,
            RequiresNormalization: false,
            HighRiskForBlackScreen: false,
            Reason: $"DPI {observedDpiScalePercent}% matches target {desired}%.");
    }

    public static int NormalizeSupportedLevel(int requestedPercent)
    {
        if (requestedPercent <= 100)
        {
            return 100;
        }

        int closest = SupportedDpiLevels[0];
        int minDelta = Math.Abs(requestedPercent - closest);
        foreach (int level in SupportedDpiLevels)
        {
            int delta = Math.Abs(requestedPercent - level);
            if (delta < minDelta)
            {
                minDelta = delta;
                closest = level;
            }
        }

        return closest;
    }
}
