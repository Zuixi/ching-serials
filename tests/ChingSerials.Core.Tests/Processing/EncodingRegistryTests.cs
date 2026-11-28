using ChingSerials.Core.Processing;
using Xunit;

namespace ChingSerials.Core.Tests.Processing;

public sealed class EncodingRegistryTests
{
    [Theory]
    [InlineData(TextEncodingKind.Utf8)]
    [InlineData(TextEncodingKind.Gbk)]
    [InlineData(TextEncodingKind.Gb18030)]
    public void RoundTrip_ChineseText_WorksAcrossUtf8GbkAndGb18030(TextEncodingKind kind)
    {
        const string sample = "你好串口 12345";
        var encoding = EncodingRegistry.GetEncoding(kind);
        var encoded = encoding.GetBytes(sample);

        var decoded = EncodingRegistry.DecodeWithHexEscape(encoded, kind, out var escapedCount);

        Assert.Equal(sample, decoded);
        Assert.Equal(0, escapedCount);
    }

    [Fact]
    public void DecodeWithHexEscape_InvalidBytesRenderAsHexEscapeAndNeverReplacementChar()
    {
        var invalidUtf8 = new byte[] { (byte)'A', 0xFF, 0x80, (byte)'B' };

        var decoded = EncodingRegistry.DecodeWithHexEscape(invalidUtf8, TextEncodingKind.Utf8, out var escapedCount);

        Assert.Equal(@"A\xFF\x80B", decoded);
        Assert.DoesNotContain('\uFFFD', decoded);
        Assert.Equal(2, escapedCount);
    }

    [Fact]
    public void DecodeWithHexEscape_EscapesEmbeddedNulByteSoUiNeverTruncates()
    {
        var withNul = new byte[] { (byte)'O', (byte)'K', 0x00, (byte)'!' };

        var decoded = EncodingRegistry.DecodeWithHexEscape(withNul, TextEncodingKind.Utf8, out var escapedCount);

        Assert.Equal(@"OK\x00!", decoded);
        Assert.Equal(0, escapedCount);
    }

    [Fact]
    public void GarbledDataDetector_FlagsWrongBaudNoiseAndStaysQuietOnValidText()
    {
        var noise = new byte[] { 0xFF, 0xFE, 0x80, 0x01, 0x02, 0xF0, 0xE1, 0xC2, 0x07, 0x7F, 0x99, 0xAA };
        _ = EncodingRegistry.DecodeWithHexEscape(noise, TextEncodingKind.Utf8, out var escapedNoise);
        var unexpectedNoise = GarbledDataDetector.CountUnexpectedControlBytes(noise);

        Assert.True(GarbledDataDetector.LooksLikeBaudMismatch(noise.Length, escapedNoise, unexpectedNoise));

        var validUtf8 = EncodingRegistry.GetEncoding(TextEncodingKind.Utf8).GetBytes("System boot OK\r\n你好串口\r\n");
        _ = EncodingRegistry.DecodeWithHexEscape(validUtf8, TextEncodingKind.Utf8, out var escapedValid);
        var unexpectedValid = GarbledDataDetector.CountUnexpectedControlBytes(validUtf8);

        Assert.False(GarbledDataDetector.LooksLikeBaudMismatch(validUtf8.Length, escapedValid, unexpectedValid));
    }

    [Fact]
    public void DecodeWithHexEscape_LargePayloadAndRepeatedCalls_MaintainExactEscapeCounts()
    {
        var large = new byte[1024];
        Array.Fill(large, (byte)'A');
        large[10] = 0xFF;
        large[500] = 0x80;
        large[900] = 0xFE;

        var first = EncodingRegistry.DecodeWithHexEscape(large, TextEncodingKind.Utf8, out var firstEscaped);
        var second = EncodingRegistry.DecodeWithHexEscape("Hello"u8, TextEncodingKind.Utf8, out var secondEscaped);

        Assert.Equal(3, firstEscaped);
        Assert.Contains(@"\xFF", first, StringComparison.Ordinal);
        Assert.Contains(@"\x80", first, StringComparison.Ordinal);
        Assert.Contains(@"\xFE", first, StringComparison.Ordinal);
        Assert.Equal("Hello", second);
        Assert.Equal(0, secondEscaped);

        // Also verify invalid DBCS sequence escape works for GBK codepage (CodePagesEncodingProvider):
        // 0x81 is a GBK lead byte paired with invalid 0x20 trail byte -> DBCS decoder falls back both bytes.
        var invalidGbk = new byte[] { (byte)'X', 0x81, (byte)' ', (byte)'Y' };
        var decodedGbk = EncodingRegistry.DecodeWithHexEscape(invalidGbk, TextEncodingKind.Gbk, out var gbkEscaped);
        Assert.Equal(@"X\x81\x20Y", decodedGbk);
        Assert.Equal(2, gbkEscaped);
    }
}
