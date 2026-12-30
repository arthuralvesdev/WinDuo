using System.Text;

namespace WinDuo.Core.Platform;

/// <summary>
/// Builds Windows command lines following the Microsoft C/C++ runtime (<c>CommandLineToArgvW</c>)
/// quoting and backslash-escaping rules so arguments with spaces, embedded quotes, or trailing
/// backslashes are never corrupted or injected.
/// </summary>
public static class WindowsCommandLineBuilder
{
    public static string Build(string executablePath, IReadOnlyList<string> arguments)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        var sb = new StringBuilder();
        sb.Append(QuoteArgument(executablePath));

        foreach (string arg in arguments)
        {
            sb.Append(' ');
            sb.Append(QuoteArgument(arg));
        }

        return sb.ToString();
    }

    public static string QuoteArgument(string argument)
    {
        ArgumentNullException.ThrowIfNull(argument);
        if (argument.Length == 0)
        {
            return "\"\"";
        }

        bool needsQuotes = false;
        foreach (char c in argument)
        {
            if (c is ' ' or '\t' or '"' or '\n' or '\v')
            {
                needsQuotes = true;
                break;
            }
        }

        if (!needsQuotes)
        {
            return argument;
        }

        var sb = new StringBuilder(argument.Length + 4);
        sb.Append('"');

        int backslashes = 0;
        foreach (char c in argument)
        {
            if (c == '\\')
            {
                backslashes++;
            }
            else if (c == '"')
            {
                // Double all preceding backslashes, plus one more to escape the quote itself.
                sb.Append('\\', (backslashes * 2) + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }

                sb.Append(c);
            }
        }

        if (backslashes > 0)
        {
            // Double trailing backslashes so they do not escape the closing quote.
            sb.Append('\\', backslashes * 2);
        }

        sb.Append('"');
        return sb.ToString();
    }
}
