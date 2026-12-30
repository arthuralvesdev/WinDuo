using System.Text.RegularExpressions;

namespace WinDuo.Core.Domain;

/// <summary>
/// Validated WinDuo instance identifier enforcing the <c>winduo-*</c> naming convention.
/// Safe for Windows local user names (max 20 chars), file paths, and log prefixes.
/// </summary>
public readonly partial record struct InstanceName
{
    public const string RequiredPrefix = "winduo-";
    public const int MaxLength = 20;

    public string Value { get; }

    private InstanceName(string value) => Value = value;

    public static InstanceName Parse(string raw)
    {
        if (!TryParse(raw, out var name, out var error))
        {
            throw new ArgumentException(error, nameof(raw));
        }

        return name;
    }

    public static bool TryParse(string? raw, out InstanceName name, out string error)
    {
        name = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Instance name cannot be empty.";
            return false;
        }

        string normalized = raw.Trim().ToLowerInvariant();
        if (!normalized.StartsWith(RequiredPrefix, StringComparison.Ordinal))
        {
            error = $"Instance name '{raw}' must start with '{RequiredPrefix}'.";
            return false;
        }

        if (normalized.Length <= RequiredPrefix.Length)
        {
            error = $"Instance name '{raw}' must include a suffix after '{RequiredPrefix}'.";
            return false;
        }

        if (normalized.Length > MaxLength)
        {
            error = $"Instance name '{normalized}' exceeds {MaxLength} characters (Windows SAM account limit).";
            return false;
        }

        if (!ValidPattern().IsMatch(normalized))
        {
            error = $"Instance name '{normalized}' may contain only lowercase ASCII letters, digits, and single hyphens.";
            return false;
        }

        name = new InstanceName(normalized);
        error = string.Empty;
        return true;
    }

    public override string ToString() => Value ?? string.Empty;

    [GeneratedRegex("^winduo-[a-z0-9]+(-[a-z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidPattern();
}
