using System.Buffers;
using ChingSerials.Cli.Cli.Text;
using Xunit;

namespace ChingSerials.Cli.Tests.Text;

public sealed class HexDumpFormatterTests
{
    [Fact]
    public void Format_EmitsLowerCaseBytesSixteenPerLineWithCrlf()
    {
        var bytes = Enumerable.Range(0, 16).Select(static value => (byte)value).ToArray();

        var text = new HexDumpFormatter().Format(bytes);

        Assert.Equal("00 01 02 03 04 05 06 07 08 09 0a 0b 0c 0d 0e 0f\r\n", text);
    }

    [Fact]
    public void Write_WrapsAtChunkBoundaryWithoutSplittingALine()
    {
        var formatter = new HexDumpFormatter();
        var writer = new ArrayBufferWriter<char>();

        formatter.Write(Enumerable.Range(0, 10).Select(static value => (byte)value).ToArray(), writer);
        Assert.Equal(string.Empty, new string(writer.WrittenSpan));

        formatter.Write(Enumerable.Range(10, 10).Select(static value => (byte)value).ToArray(), writer);
        Assert.Equal("00 01 02 03 04 05 06 07 08 09 0a 0b 0c 0d 0e 0f\r\n", new string(writer.WrittenSpan));

        formatter.FlushLine(writer);
        Assert.Equal(
            "00 01 02 03 04 05 06 07 08 09 0a 0b 0c 0d 0e 0f\r\n10 11 12 13\r\n",
            new string(writer.WrittenSpan));
    }

    [Fact]
    public void Format_EmitsFullLineThenFlushesTrailingPartialLine()
    {
        var bytes = Enumerable.Range(0x10, 20).Select(static value => (byte)value).ToArray();

        var text = new HexDumpFormatter().Format(bytes);

        Assert.Equal(
            "10 11 12 13 14 15 16 17 18 19 1a 1b 1c 1d 1e 1f\r\n20 21 22 23\r\n",
            text);
    }

    [Fact]
    public void FlushLine_WithNoBufferedBytes_DoesNotEmitAnything()
    {
        var formatter = new HexDumpFormatter();
        var writer = new ArrayBufferWriter<char>();

        formatter.FlushLine(writer);

        Assert.Equal(string.Empty, new string(writer.WrittenSpan));
    }

    [Fact]
    public void Format_EmptyInput_ReturnsEmptyString()
    {
        Assert.Equal(string.Empty, new HexDumpFormatter().Format(ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void Format_PadsSingleDigitValuesWithLeadingZero()
    {
        var text = new HexDumpFormatter().Format(new byte[] { 0x00, 0x01, 0x0A, 0xFF });

        Assert.Equal("00 01 0a ff\r\n", text);
    }
}
