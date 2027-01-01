using System.Text;
using WinDuo.Core.Platform;
using Xunit;

namespace WinDuo.Core.Tests;

public sealed class WindowsEnvironmentBlockBuilderTests
{
    [Fact]
    public void ParseBlock_ReadsEntriesAndPreservesDriveHiddenVariablesAndEqualsInValues()
    {
        char[] raw = "=C:=C:\\Windows\0USERPROFILE=C:\\Users\\winduo-seat1\0OPTS=a=1;b=2\0\0".ToCharArray();

        var parsed = WindowsEnvironmentBlockBuilder.ParseBlock(raw);

        Assert.Equal(3, parsed.Count);
        Assert.Equal(@"C:\Windows", parsed["=C:"]);
        Assert.Equal(@"C:\Users\winduo-seat1", parsed["USERPROFILE"]);
        Assert.Equal("a=1;b=2", parsed["OPTS"]);
    }

    [Fact]
    public void Merge_OverridesCaseInsensitivelyAndSortsAlphabetically()
    {
        var baseEnv = new Dictionary<string, string>
        {
            ["USERPROFILE"] = @"C:\Users\winduo-seat1",
            ["TEMP"] = @"C:\Users\winduo-seat1\AppData\Local\Temp",
            ["PATH"] = @"C:\Windows\System32"
        };

        var overrides = new Dictionary<string, string>
        {
            ["path"] = @"C:\Windows\System32;C:\Tools",
            ["WINDUO_INSTANCE"] = "winduo-seat1",
            ["APPDATA"] = @"C:\Users\winduo-seat1\AppData\Roaming"
        };

        var merged = WindowsEnvironmentBlockBuilder.Merge(baseEnv, overrides);

        Assert.Equal(5, merged.Count);
        Assert.Equal(["APPDATA", "path", "TEMP", "USERPROFILE", "WINDUO_INSTANCE"], merged.Select(kv => kv.Key).ToArray());
        Assert.Equal(@"C:\Windows\System32;C:\Tools", merged.Single(kv => kv.Key.Equals("PATH", StringComparison.OrdinalIgnoreCase)).Value);
    }

    [Fact]
    public void BuildUnicodeBlockChars_ProducesDoubleNullTerminatedSortedBlock()
    {
        var baseEnv = new Dictionary<string, string>
        {
            ["Z_VAR"] = "last",
            ["A_VAR"] = "first"
        };

        var overrides = new Dictionary<string, string>
        {
            ["m_var"] = "middle"
        };

        char[] chars = WindowsEnvironmentBlockBuilder.BuildUnicodeBlockChars(baseEnv, overrides);
        string expected = "A_VAR=first\0m_var=middle\0Z_VAR=last\0\0";

        Assert.Equal(expected, new string(chars));
        Assert.Equal('\0', chars[^1]);
        Assert.Equal('\0', chars[^2]);

        var roundTrip = WindowsEnvironmentBlockBuilder.ParseBlock(chars);
        Assert.Equal("first", roundTrip["A_VAR"]);
        Assert.Equal("middle", roundTrip["M_VAR"]);
        Assert.Equal("last", roundTrip["Z_VAR"]);
    }

    [Fact]
    public void BuildUnicodeBlockBytes_EncodesUtf16LeWithDoubleNullTerminator()
    {
        byte[] bytes = WindowsEnvironmentBlockBuilder.BuildUnicodeBlockBytes(
            new Dictionary<string, string> { ["FOO"] = "bar" },
            overrides: null);

        Assert.Equal(Encoding.Unicode.GetBytes("FOO=bar\0\0"), bytes);
    }

    [Fact]
    public void BuildUnicodeBlockChars_EmptyEnvironment_ProducesDoubleNull()
    {
        char[] chars = WindowsEnvironmentBlockBuilder.BuildUnicodeBlockChars(
            new Dictionary<string, string>(),
            overrides: null);

        Assert.Equal(['\0', '\0'], chars);
    }

    [Theory]
    [InlineData("", "val")]
    [InlineData("BAD=KEY", "val")]
    [InlineData("BAD\0KEY", "val")]
    [InlineData("GOOD_KEY", "bad\0val")]
    public void ValidateOverrides_RejectsInvalidKeysOrValues(string key, string value)
    {
        var overrides = new Dictionary<string, string> { [key] = value };

        Assert.Throws<ArgumentException>(() => WindowsEnvironmentBlockBuilder.ValidateOverrides(overrides));
    }
}
