using ChingSerials.Core.Processing;
using Xunit;

namespace ChingSerials.Core.Tests.Processing;

public sealed class DelimiterParserTests
{
    [Theory]
    [InlineData("\\n", (byte)'\n')]
    [InlineData("\\r", (byte)'\r')]
    [InlineData("\\0", 0x00)]
    [InlineData("\\t", (byte)'\t')]
    [InlineData("0x7E", 0x7E)]
    [InlineData("0x0a", 0x0A)]
    [InlineData("\\xFF", 0xFF)]
    [InlineData("0x5", 0x05)]
    [InlineData(";", (byte)';')]
    [InlineData(" ", (byte)' ')]
    [InlineData("  0x7e  ", 0x7E)]
    public void TryParseDelimiterByte_ValidInputs_ReturnsExpectedByte(string input, byte expected)
    {
        Assert.True(DelimiterParser.TryParseDelimiterByte(input, out var actual));
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("0x100")]
    [InlineData("0xGG")]
    [InlineData("\\x")]
    [InlineData("ab")]
    [InlineData("中")]
    public void TryParseDelimiterByte_InvalidInputs_ReturnsFalse(string input)
    {
        Assert.False(DelimiterParser.TryParseDelimiterByte(input, out _));
    }

    [Theory]
    [InlineData((byte)'\n', "\\n")]
    [InlineData((byte)'\r', "\\r")]
    [InlineData(0x00, "\\0")]
    [InlineData((byte)'\t', "\\t")]
    [InlineData((byte)';', ";")]
    [InlineData((byte)' ', "0x20")]
    [InlineData(0x7E, "~")]
    [InlineData(0xAA, "0xAA")]
    public void FormatDelimiterByte_ReturnsReadableRepresentation(byte input, string expected)
    {
        Assert.Equal(expected, DelimiterParser.FormatDelimiterByte(input));
    }
}
