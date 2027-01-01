using System.Text;

namespace WinDuo.Core.Platform;

/// <summary>
/// Parses, merges, validates, and formats Windows UTF-16 (<c>CREATE_UNICODE_ENVIRONMENT</c>)
/// environment blocks for cross-session <c>CreateProcessAsUserW</c> launches.
/// </summary>
/// <remarks>
/// Windows expects a Unicode environment block to consist of NUL-terminated <c>NAME=VALUE</c>
/// entries sorted case-insensitively by variable name, terminated by an extra NUL character
/// (double-NUL termination).
/// </remarks>
public static class WindowsEnvironmentBlockBuilder
{
    /// <summary>
    /// Validates custom environment variable overrides before merging or invoking Win32 APIs.
    /// </summary>
    public static void ValidateOverrides(IReadOnlyDictionary<string, string> overrides)
    {
        ArgumentNullException.ThrowIfNull(overrides);

        foreach (var (key, value) in overrides)
        {
            if (string.IsNullOrEmpty(key))
            {
                throw new ArgumentException("Environment variable name cannot be null or empty.", nameof(overrides));
            }

            if (key.Contains('=', StringComparison.Ordinal))
            {
                throw new ArgumentException($"Environment variable name '{key}' cannot contain '='.", nameof(overrides));
            }

            if (key.Contains('\0', StringComparison.Ordinal))
            {
                throw new ArgumentException("Environment variable name cannot contain NUL characters.", nameof(overrides));
            }

            if (value is null)
            {
                throw new ArgumentException($"Environment variable '{key}' cannot have a null value.", nameof(overrides));
            }

            if (value.Contains('\0', StringComparison.Ordinal))
            {
                throw new ArgumentException($"Environment variable '{key}' value cannot contain NUL characters.", nameof(overrides));
            }
        }
    }

    /// <summary>
    /// Parses a NUL-separated, double-NUL-terminated Windows Unicode environment block.
    /// Preserves special Windows per-drive entries such as <c>=C:=C:\Windows</c>.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ParseBlock(ReadOnlySpan<char> block)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int index = 0;

        while (index < block.Length)
        {
            if (block[index] == '\0')
            {
                break;
            }

            int nextNull = block[index..].IndexOf('\0');
            ReadOnlySpan<char> entry = nextNull < 0 ? block[index..] : block.Slice(index, nextNull);
            index = nextNull < 0 ? block.Length : index + nextNull + 1;

            if (entry.IsEmpty)
            {
                break;
            }

            // Special Windows per-drive entries start with '=' (e.g. "=C:=C:\Windows"), so search from index 1.
            int searchStart = entry[0] == '=' ? 1 : 0;
            int equalsOffset = entry[searchStart..].IndexOf('=');
            if (equalsOffset <= 0)
            {
                continue;
            }

            int splitIndex = searchStart + equalsOffset;
            string name = entry[..splitIndex].ToString();
            string value = entry[(splitIndex + 1)..].ToString();
            result[name] = value;
        }

        return result;
    }

    /// <summary>
    /// Merges <paramref name="overrides"/> onto <paramref name="baseEnvironment"/> using
    /// Windows case-insensitive key semantics, returning a sorted dictionary of entries.
    /// </summary>
    public static IReadOnlyList<KeyValuePair<string, string>> Merge(
        IReadOnlyDictionary<string, string> baseEnvironment,
        IReadOnlyDictionary<string, string>? overrides)
    {
        ArgumentNullException.ThrowIfNull(baseEnvironment);

        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in baseEnvironment)
        {
            if (string.IsNullOrEmpty(key) ||
                key.Contains('\0', StringComparison.Ordinal) ||
                value is null ||
                value.Contains('\0', StringComparison.Ordinal))
            {
                continue;
            }

            merged[key] = value;
        }

        if (overrides is { Count: > 0 })
        {
            ValidateOverrides(overrides);

            foreach (var (key, value) in overrides)
            {
                // Replace any existing case-variant key cleanly so the override's casing is deterministic.
                merged.Remove(key);
                merged[key] = value;
            }
        }

        var ordered = merged.ToList();
        ordered.Sort(static (a, b) => string.Compare(a.Key, b.Key, StringComparison.OrdinalIgnoreCase));
        return ordered;
    }

    /// <summary>
    /// Builds a double-NUL-terminated UTF-16 character buffer suitable for passing to
    /// <c>CreateProcessAsUserW</c> with <c>CREATE_UNICODE_ENVIRONMENT</c>.
    /// </summary>
    public static char[] BuildUnicodeBlockChars(
        IReadOnlyDictionary<string, string> baseEnvironment,
        IReadOnlyDictionary<string, string>? overrides)
    {
        var entries = Merge(baseEnvironment, overrides);
        if (entries.Count == 0)
        {
            return ['\0', '\0'];
        }

        int totalLength = 1; // Final terminating NUL.
        foreach (var (key, value) in entries)
        {
            totalLength += key.Length + 1 + value.Length + 1; // KEY=VALUE\0
        }

        char[] buffer = new char[totalLength];
        int pos = 0;

        foreach (var (key, value) in entries)
        {
            key.CopyTo(0, buffer, pos, key.Length);
            pos += key.Length;
            buffer[pos++] = '=';
            value.CopyTo(0, buffer, pos, value.Length);
            pos += value.Length;
            buffer[pos++] = '\0';
        }

        buffer[pos] = '\0';
        return buffer;
    }

    /// <summary>
    /// Builds a double-NUL-terminated UTF-16LE byte array suitable for binary inspection or interop.
    /// </summary>
    public static byte[] BuildUnicodeBlockBytes(
        IReadOnlyDictionary<string, string> baseEnvironment,
        IReadOnlyDictionary<string, string>? overrides)
    {
        char[] chars = BuildUnicodeBlockChars(baseEnvironment, overrides);
        return Encoding.Unicode.GetBytes(chars);
    }
}
