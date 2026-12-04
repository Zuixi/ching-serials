using System.Buffers;
using ChingSerials.Cli.Cli.Args;
using ChingSerials.Cli.Cli.Text;
using ChingSerials.Core;
using ChingSerials.Core.Processing;
using Xunit;

namespace ChingSerials.Cli.Tests.Text;

public sealed class TxEncoderTests
{
    [Fact]
    public void Utf8_EncodesEmojiWithoutReplacement()
    {
        var encoder = new TxEncoder(TextEncodingKind.Utf8);

        var bytes = encoder.Encode("😀", out var unmappable);

        Assert.Equal(RxTranscoder.EncodeUtf8("😀"), bytes);
        Assert.Equal(0, unmappable);
    }

    [Fact]
    public void Utf8_CarriesHighSurrogateAcrossCalls()
    {
        var encoder = new TxEncoder(TextEncodingKind.Utf8);
        var writer = new ArrayBufferWriter<byte>();

        var first = encoder.Encode("\uD83D", writer);
        var second = encoder.Encode("\uDE00", writer);

        Assert.Equal(0, first);
        Assert.Equal(0, second);
        Assert.Equal(RxTranscoder.EncodeUtf8("😀"), writer.WrittenSpan.ToArray());
        Assert.Equal(0, encoder.TotalUnmappableCount);
    }

    [Fact]
    public void Ascii_CountsEachUnmappableCharacterAndUsesQuestionMark()
    {
        var encoder = new TxEncoder(TextEncodingKind.Ascii);

        var bytes = encoder.Encode("中A文", out var unmappable);

        Assert.Equal(2, unmappable);
        Assert.Equal(new byte[] { (byte)'?', (byte)'A', (byte)'?' }, bytes);
        Assert.Equal(2, encoder.TotalUnmappableCount);
    }

    [Fact]
    public void Gbk_EncodesChineseAndReplacesUnmappableSurrogates()
    {
        var encoder = new TxEncoder(TextEncodingKind.Gbk);

        var bytes = encoder.Encode("中", out var chineseUnmappable);
        Assert.Equal(0, chineseUnmappable);
        Assert.Equal(new byte[] { 0xD6, 0xD0 }, bytes);

        var withEmoji = encoder.Encode("A😀", out var emojiUnmappable);
        Assert.Equal(1, emojiUnmappable);
        Assert.Equal(new byte[] { (byte)'A', (byte)'?' }, withEmoji);
    }

    [Fact]
    public void Ascii_ReplacesEmojiSplitAcrossCallsWithOneReplacement()
    {
        var encoder = new TxEncoder(TextEncodingKind.Ascii);

        var first = encoder.Encode("\uD83D", out var firstUnmappable);
        var second = encoder.Encode("\uDE00", out var secondUnmappable);

        Assert.Empty(first);
        Assert.Equal(0, firstUnmappable);
        Assert.Equal(new byte[] { (byte)'?' }, second);
        Assert.Equal(1, secondUnmappable);
        Assert.Equal(1, encoder.TotalUnmappableCount);
    }

    [Fact]
    public void Gb18030_EncodesEmojiAsFourBytes()
    {
        var encoder = new TxEncoder(TextEncodingKind.Gb18030);

        var bytes = encoder.Encode("😀", out var unmappable);

        Assert.Equal(0, unmappable);
        Assert.Equal(EncodingRegistry.GetEncoding(TextEncodingKind.Gb18030).GetBytes("😀"), bytes);
        Assert.Equal(4, bytes.Length);
    }

    [Theory]
    [InlineData("Cr", "a\rb", new byte[] { (byte)'a', 0x0D, (byte)'b' })]
    [InlineData("Lf", "a\rb", new byte[] { (byte)'a', 0x0A, (byte)'b' })]
    [InlineData("CrLf", "a\rb", new byte[] { (byte)'a', 0x0D, 0x0A, (byte)'b' })]
    public void EnterTranslation_AppliesRequestedLineEnding(string mode, string input, byte[] expected)
    {
        var encoder = new TxEncoder(TextEncodingKind.Utf8, Enum.Parse<EnterKeyMode>(mode));

        var bytes = encoder.Encode(input, out _);

        Assert.Equal(expected, bytes);
    }

    [Theory]
    [InlineData("Del", new byte[] { 0x7F })]
    [InlineData("Bs", new byte[] { 0x08 })]
    public void BackspaceTranslation_AppliesRequestedByte(string mode, byte[] expected)
    {
        var encoder = new TxEncoder(TextEncodingKind.Utf8, EnterKeyMode.Cr, Enum.Parse<BackspaceMode>(mode));

        var bytes = encoder.Encode("\u007F", out _);

        Assert.Equal(expected, bytes);
    }

    [Fact]
    public void Reset_ClearsEncoderStateAndUnmappableCounter()
    {
        var encoder = new TxEncoder(TextEncodingKind.Ascii);
        encoder.Encode("中", out _);

        encoder.Reset();

        Assert.Equal(0, encoder.TotalUnmappableCount);
        Assert.Equal(new byte[] { (byte)'A' }, encoder.Encode("A", out var unmappable));
        Assert.Equal(0, unmappable);
    }
}
