using WinDuo.Core.Domain;
using Xunit;

namespace WinDuo.Core.Tests;

public sealed class InstanceNameTests
{
    [Theory]
    [InlineData("winduo-seat1", "winduo-seat1")]
    [InlineData("  WinDuo-Seat2 ", "winduo-seat2")]
    [InlineData("winduo-tv-living", "winduo-tv-living")]
    public void Parse_ValidNames_Normalizes(string raw, string expected)
    {
        Assert.Equal(expected, InstanceName.Parse(raw).Value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("seat1")]
    [InlineData("winduo-")]
    [InlineData("winduo-seat_1")]
    [InlineData("winduo--seat")]
    [InlineData("winduo-seat-")]
    [InlineData("winduo-this-is-too-long")]
    [InlineData("winduo-../evil")]
    public void TryParse_InvalidNames_Rejected(string raw)
    {
        Assert.False(InstanceName.TryParse(raw, out _, out string error));
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public void Parse_MaxLengthMatchesWindowsSamLimit()
    {
        Assert.Equal(20, InstanceName.MaxLength);
        Assert.Equal(20, InstanceName.Parse("winduo-abcdefghijklm").Value.Length);
    }
}
