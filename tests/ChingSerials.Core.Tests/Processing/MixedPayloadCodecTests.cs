using ChingSerials.Core.Processing;
using Xunit;

namespace ChingSerials.Core.Tests.Processing;

public sealed class MixedPayloadCodecTests
{
    [Fact]
    public void TryParse_TextAndEscapes_ProducesExactByteSequence()
    {
        var result = MixedPayloadCodec.TryParse(@"AT+TEST=\xAA\x55\r\n\t\0\\", TextEncodingKind.Utf8);

        Assert.True(result.IsSuccess);
        Assert.Null(result.ErrorCode);
        Assert.Null(result.ErrorPosition);

        byte[] expected =
        [
            (byte)'A', (byte)'T', (byte)'+', (byte)'T', (byte)'E', (byte)'S', (byte)'T', (byte)'=',
            0xAA, 0x55, (byte)'\r', (byte)'\n', (byte)'\t', 0x00, (byte)'\\',
        ];
        Assert.Equal(expected, result.Bytes);
    }

    [Fact]
    public void TryParse_GbkTextWithHexEscapes_EncodesMultibyteCorrectly()
    {
        var result = MixedPayloadCodec.TryParse(@"\xAA你好\x55", TextEncodingKind.Gbk);

        Assert.True(result.IsSuccess);
        var gbkHello = EncodingRegistry.GetEncoding(TextEncodingKind.Gbk).GetBytes("你好");
        byte[] expected = [0xAA, .. gbkHello, 0x55];
        Assert.Equal(expected, result.Bytes);
    }

    [Fact]
    public void TryParse_EmptyOrNull_ReturnsEmptySuccess()
    {
        Assert.True(MixedPayloadCodec.TryParse(string.Empty).IsSuccess);
        Assert.Empty(MixedPayloadCodec.TryParse(string.Empty).Bytes);
        Assert.True(MixedPayloadCodec.TryParse(null).IsSuccess);
    }

    [Theory]
    [InlineData(@"AT\", 2, MixedPayloadCodec.ErrorInvalidEscape)]
    [InlineData(@"AT\q", 3, MixedPayloadCodec.ErrorInvalidEscape)]
    [InlineData(@"AT\xA", 2, MixedPayloadCodec.ErrorInvalidHexEscape)]
    [InlineData(@"AT\xGZ", 4, MixedPayloadCodec.ErrorInvalidHexEscape)]
    [InlineData(@"AT\xAG", 5, MixedPayloadCodec.ErrorInvalidHexEscape)]
    public void TryParse_InvalidEscapes_ReportsErrorCodeAndPosition(string input, int expectedPos, string expectedCode)
    {
        var result = MixedPayloadCodec.TryParse(input, TextEncodingKind.Utf8);

        Assert.False(result.IsSuccess);
        Assert.Equal(expectedCode, result.ErrorCode);
        Assert.Equal(expectedPos, result.ErrorPosition);
        Assert.Empty(result.Bytes);
    }
}
