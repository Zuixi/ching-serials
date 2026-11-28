using ChingSerials.Core.Processing;
using Xunit;

namespace ChingSerials.Core.Tests.Processing;

public sealed class HexCodecTests
{
    [Theory]
    [InlineData("01 03 00 00 00 02", new byte[] { 0x01, 0x03, 0x00, 0x00, 0x00, 0x02 })]
    [InlineData("010300000002", new byte[] { 0x01, 0x03, 0x00, 0x00, 0x00, 0x02 })]
    [InlineData("0x01 0X03, 0xFF; 0xab-cd", new byte[] { 0x01, 0x03, 0xFF, 0xAB, 0xCD })]
    [InlineData("  aa\tbb\r\ncc  ", new byte[] { 0xAA, 0xBB, 0xCC })]
    [InlineData("", new byte[0])]
    [InlineData("   \t\r\n  ", new byte[0])]
    public void TryParse_AcceptsForgivingHexFormats(string input, byte[] expected)
    {
        var result = HexCodec.TryParse(input);

        Assert.True(result.IsSuccess);
        Assert.Equal(expected, result.Bytes);
        Assert.Null(result.ErrorPosition);
        Assert.Null(result.ErrorCode);
    }

    [Fact]
    public void TryParse_RejectsOddLengthWithExactPosition()
    {
        var result = HexCodec.TryParse("01 3");

        Assert.False(result.IsSuccess);
        Assert.Empty(result.Bytes);
        Assert.Equal(3, result.ErrorPosition);
        Assert.Equal(HexCodec.ErrorOddLength, result.ErrorCode);
    }

    [Fact]
    public void TryParse_RejectsInvalidCharacterWithExactPosition()
    {
        var result = HexCodec.TryParse("01 0G FF");

        Assert.False(result.IsSuccess);
        Assert.Empty(result.Bytes);
        Assert.Equal(4, result.ErrorPosition);
        Assert.Equal(HexCodec.ErrorInvalidChar, result.ErrorCode);
    }

    [Fact]
    public void FormatHex_AndTryParse_RoundTripAll256ByteValues()
    {
        var allBytes = new byte[256];
        for (var i = 0; i < 256; i++)
        {
            allBytes[i] = (byte)i;
        }

        var formattedUpper = HexCodec.FormatHex(allBytes, uppercase: true);
        var formattedLower = HexCodec.FormatHex(allBytes, uppercase: false);

        Assert.StartsWith("00 01 02", formattedUpper, StringComparison.Ordinal);
        Assert.EndsWith("FD FE FF", formattedUpper, StringComparison.Ordinal);
        Assert.EndsWith("fd fe ff", formattedLower, StringComparison.Ordinal);

        var parsed = HexCodec.TryParse(formattedUpper);
        Assert.True(parsed.IsSuccess);
        Assert.Equal(allBytes, parsed.Bytes);
    }

    [Fact]
    public void FormatHexAscii_AlignsShortExactAndMultiRowPayloads()
    {
        var shortText = HexCodec.FormatHexAscii("Hi\0!"u8, bytesPerRow: 16);
        Assert.Equal("0000  48 69 00 21                                      |Hi.!|", shortText);

        var exactRow = new byte[16];
        for (var i = 0; i < 16; i++)
        {
            exactRow[i] = (byte)('A' + i);
        }

        var exactText = HexCodec.FormatHexAscii(exactRow, bytesPerRow: 16);
        Assert.DoesNotContain('\n', exactText);
        Assert.Contains("|ABCDEFGHIJKLMNOP|", exactText, StringComparison.Ordinal);

        var multiRow = new byte[20];
        for (var i = 0; i < 20; i++)
        {
            multiRow[i] = (byte)(0x30 + (i % 10));
        }

        var lines = HexCodec.FormatHexAscii(multiRow, bytesPerRow: 16).Split('\n');
        Assert.Equal(2, lines.Length);
        Assert.StartsWith("0000  ", lines[0], StringComparison.Ordinal);
        Assert.StartsWith("0010  ", lines[1], StringComparison.Ordinal);
        Assert.Equal(lines[0].IndexOf('|'), lines[1].IndexOf('|'));
    }

    [Fact]
    public void LineEndingHelper_AppendsExpectedSequences()
    {
        var basePayload = "AT"u8;

        Assert.Equal("AT"u8.ToArray(), LineEndingHelper.Append(basePayload, LineEndingKind.None));
        Assert.Equal("AT\n"u8.ToArray(), LineEndingHelper.Append(basePayload, LineEndingKind.Lf));
        Assert.Equal("AT\r"u8.ToArray(), LineEndingHelper.Append(basePayload, LineEndingKind.Cr));
        Assert.Equal("AT\r\n"u8.ToArray(), LineEndingHelper.Append(basePayload, LineEndingKind.CrLf));
    }
}
