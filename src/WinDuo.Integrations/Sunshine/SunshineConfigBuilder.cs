using System.Globalization;
using System.Text;
using WinDuo.Core.Domain;

namespace WinDuo.Integrations.Sunshine;

/// <summary>
/// Produces a per-instance <c>sunshine.conf</c>. Keys were checked against
/// SunshineStream/Sunshine <c>src/config.cpp</c> and <c>docs/configuration.md</c> (commit 2db60ea).
/// WinDuo owns only the keys listed in <see cref="ManagedKeys"/>; any other key a user adds to an
/// existing file is preserved.
/// </summary>
public static class SunshineConfigBuilder
{
    public static readonly IReadOnlyList<string> ManagedKeys =
    [
        "sunshine_name", "port", "port_profile", "bind_address", "origin_web_ui_allowed", "upnp",
        "file_state", "credentials_file", "log_path", "file_apps", "pkey", "cert", "adapter_name",
        "min_log_level",
    ];

    public static IReadOnlyDictionary<string, string> BuildManagedValues(
        SessionProfile profile,
        NetworkAllocation network,
        string configDirectory)
    {
        if (network.SunshineBasePort is < 1029 or > 65514)
        {
            throw new ArgumentOutOfRangeException(nameof(network), "Sunshine port must be in 1029-65514 (standard profile).");
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["sunshine_name"] = profile.Name,
            ["port"] = network.SunshineBasePort.ToString(CultureInfo.InvariantCulture),
            ["port_profile"] = "standard",
            // Web UI reachable only from this PC: the service manages pairing; nothing is exposed to the LAN by default.
            ["origin_web_ui_allowed"] = "pc",
            ["upnp"] = "disabled",
            ["file_state"] = Path.Combine(configDirectory, "sunshine_state.json"),
            ["credentials_file"] = Path.Combine(configDirectory, "sunshine_state.json"),
            ["log_path"] = Path.Combine(configDirectory, "sunshine.log"),
            ["file_apps"] = Path.Combine(configDirectory, "apps.json"),
            ["pkey"] = Path.Combine(configDirectory, "credentials", "cakey.pem"),
            ["cert"] = Path.Combine(configDirectory, "credentials", "cacert.pem"),
            ["min_log_level"] = "info",
        };

        if (!string.IsNullOrWhiteSpace(profile.StreamingBindAddress))
        {
            values["bind_address"] = profile.StreamingBindAddress;
        }

        if (!string.IsNullOrWhiteSpace(profile.Gpu.PreferredAdapterName))
        {
            values["adapter_name"] = profile.Gpu.PreferredAdapterName;
        }

        foreach (var (k, v) in values)
        {
            if (v.Contains('\n', StringComparison.Ordinal) || v.Contains('\r', StringComparison.Ordinal))
            {
                throw new ArgumentException($"Value for '{k}' contains a line break.", nameof(profile));
            }
        }

        return values;
    }

    /// <summary>Parses <c>key = value</c> lines; comments (#) and blank lines are kept as raw lines.</summary>
    public static List<(string? Key, string Raw)> Parse(string content)
    {
        var lines = new List<(string? Key, string Raw)>();
        foreach (string raw in content.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            string trimmed = raw.Trim();
            int eq = trimmed.IndexOf('=', StringComparison.Ordinal);
            if (trimmed.Length == 0 || trimmed.StartsWith('#') || eq <= 0)
            {
                lines.Add((null, raw));
                continue;
            }

            lines.Add((trimmed[..eq].Trim(), raw));
        }

        while (lines.Count > 0 && lines[^1].Key is null && lines[^1].Raw.Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        return lines;
    }

    /// <summary>Merges managed values into existing content, preserving user keys and comments.</summary>
    public static string Merge(string? existingContent, IReadOnlyDictionary<string, string> managed)
    {
        var output = new StringBuilder();
        var written = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(existingContent))
        {
            foreach (var (key, raw) in Parse(existingContent))
            {
                if (key is not null && ManagedKeys.Contains(key))
                {
                    if (managed.TryGetValue(key, out string? v) && written.Add(key))
                    {
                        output.Append(key).Append(" = ").Append(v).Append('\n');
                    }

                    // Managed key that WinDuo no longer sets (e.g. bind_address removed) is dropped.
                    continue;
                }

                output.Append(raw).Append('\n');
            }
        }
        else
        {
            output.Append("# Managed by WinDuo. Keys listed in WinDuo's SunshineConfigBuilder.ManagedKeys are overwritten on start.\n");
        }

        foreach (string key in ManagedKeys)
        {
            if (managed.TryGetValue(key, out string? v) && written.Add(key))
            {
                output.Append(key).Append(" = ").Append(v).Append('\n');
            }
        }

        return output.ToString();
    }
}
