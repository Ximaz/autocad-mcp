using AutocadMcp.Protocol;
using Xunit;

namespace AutocadMcp.Tests;

public class EntityHandleTests
{
    [Theory]
    [InlineData("1F3", 0x1F3)]
    [InlineData("1f3", 0x1F3)]
    [InlineData("0", 0)]
    [InlineData("0000000000000001", 1)]
    [InlineData("7FFFFFFFFFFFFFFF", long.MaxValue)]
    [InlineData("FFFFFFFFFFFFFFFF", -1)]
    public void Reads_1_to_16_hexadecimal_digits(string text, long expected)
    {
        Assert.True(EntityHandle.TryParse(text, out var value));
        Assert.Equal(expected, value);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1G3")]
    [InlineData("1F3h")]
    [InlineData("0x1F3")]
    [InlineData("-1")]
    [InlineData("+1")]
    [InlineData(" 1F3")]
    [InlineData("1F3 ")]
    [InlineData("1,5")]
    [InlineData("１F3")]
    [InlineData("00000000000000001")]
    [InlineData("10000000000000000")]
    public void Refuses_anything_else(string? text) => Assert.False(EntityHandle.TryParse(text, out _));
}
