using System.Buffers;
using ChingSerials.Cli.Cli.Args;
using ChingSerials.Cli.Cli.Text;
using ChingSerials.Core;
using ChingSerials.Core.Processing;
using Xunit;

namespace ChingSerials.Cli.Tests.Text;

public sealed class RxTranscoderTests
{
    [Theory]
    [InlineData("Raw", "Utf8", false, true)]
    [InlineData("Raw", "Utf8", true, false)]
    [InlineData("Safe", "Utf8", false, false)]
    [InlineData("Strip", "Utf8", false, false)]
    [InlineData("Raw", "Gbk", false, false)]
    [InlineData("Raw", "Gb18030", false, false)]
    [InlineData("Raw", "Ascii", false, false)]
    public void IsRawBytePassthrough_OnlyForRedirectedRawUtf8(
        string policy,
        string encoding,
        bool stdoutIsConsole,
        bool expected)
    {
        Assert.Equal(
            expected,
            RxTranscoder.IsRawBytePassthrough(
                Enum.Parse<VtPolicy>(policy),
                Enum.Parse<TextEncodingKind>(encoding),
                stdoutIsConsole));
    }

    [Theory]
    [InlineData(TextEncodingKind.Utf8)]
    [InlineData(TextEncodingKind.Gbk)]
    [InlineData(TextEncodingKind.Gb18030)]
    [InlineData(TextEncodingKind.Ascii)]
    public void LoneInvalidByte_DecodesToReplacementCharacterForEveryEncoding(TextEncodingKind encoding)
    {
        var transcoder = new RxTranscoder(encoding);

        var text = transcoder.Decode(new byte[] { 0x9B }) + transcoder.FlushIdle();

        Assert.Equal("�", text);
        Assert.DoesNotContain("?", text);
    }

    [Fact]
    public void Utf8C1Control_DecodesThenDropsUnderSafePolicy()
    {
        var transcoder = new RxTranscoder(TextEncodingKind.Utf8);

        var text = transcoder.Decode(new byte[] { 0xC2, 0x9B }) + transcoder.FlushIdle();

        Assert.Equal("\u009B", text);
        Assert.Equal(string.Empty, new VtStreamFilter(VtPolicy.Safe).Process(text));
    }

    [Fact]
    public void GbkTrailByteBracket_SurvivesSafeAndStripPolicies()
    {
        var transcoder = new RxTranscoder(TextEncodingKind.Gbk);

        var text = transcoder.Decode(new byte[] { 0x81, 0x5B }) + transcoder.FlushIdle();

        Assert.Equal(1, text.Length);
        Assert.NotEqual('[', text[0]);
        Assert.NotEqual('�', text[0]);
        Assert.Equal(text, new VtStreamFilter(VtPolicy.Safe).Process(text));
        Assert.Equal(text, new VtStreamFilter(VtPolicy.Strip).Process(text));
    }

    [Theory]
    [InlineData(TextEncodingKind.Utf8)]
    [InlineData(TextEncodingKind.Gb18030)]
    public void SupplementaryPlaneChar_SplitAtEveryByteBoundaryDecodesIntact(TextEncodingKind encoding)
    {
        const string sample = "😀";
        var bytes = EncodingRegistry.GetEncoding(encoding).GetBytes(sample);
        Assert.Equal(4, bytes.Length);

        for (var split = 0; split <= bytes.Length; split++)
        {
            var transcoder = new RxTranscoder(encoding);
            var first = transcoder.Decode(bytes.AsSpan(0, split));
            var second = transcoder.Decode(bytes.AsSpan(split));
            var flushed = transcoder.FlushIdle();

            Assert.Equal(sample, first + second + flushed);
        }

        var byteAtATime = new RxTranscoder(encoding);
        var builder = new System.Text.StringBuilder();
        foreach (var value in bytes)
        {
            builder.Append(byteAtATime.Decode(new[] { value }));
        }

        builder.Append(byteAtATime.FlushIdle());
        Assert.Equal(sample, builder.ToString());
    }

    [Fact]
    public void WriteDecoded_CarriesHighSurrogateAcrossCalls()
    {
        var transcoder = new RxTranscoder(TextEncodingKind.Utf8);
        var writer = new RecordingBufferWriter();

        transcoder.WriteDecoded("\uD83D", writer);
        Assert.Empty(writer.Chunks);

        transcoder.WriteDecoded("\uDE00", writer);

        Assert.All(writer.Chunks, static chunk => Assert.False(HasLoneSurrogate(chunk)));
        Assert.Equal("😀", string.Concat(writer.Chunks));
    }

    [Fact]
    public void WriteDecoded_ReplacesLoneHighSurrogateWhenNextChunkDoesNotContinueThePair()
    {
        var transcoder = new RxTranscoder(TextEncodingKind.Utf8);
        var writer = new RecordingBufferWriter();

        transcoder.WriteDecoded("A\uD83D", writer);
        transcoder.WriteDecoded("B", writer);

        Assert.Equal("A�B", string.Concat(writer.Chunks));
    }

    [Fact]
    public void FlushIdle_EmitsReplacementForIncompleteMultiByteSequence()
    {
        var transcoder = new RxTranscoder(TextEncodingKind.Utf8);

        Assert.Equal(string.Empty, transcoder.Decode(new byte[] { 0xF0, 0x9F, 0x98 }));
        Assert.Equal("�", transcoder.FlushIdle());
        Assert.Equal("A", transcoder.Decode(new byte[] { 0x41 }));
    }

    [Fact]
    public void Reset_ClearsIncompleteDecoderState()
    {
        var transcoder = new RxTranscoder(TextEncodingKind.Utf8);
        Assert.Equal(string.Empty, transcoder.Decode(new byte[] { 0xF0, 0x9F }));

        transcoder.Reset();

        Assert.Equal("A", transcoder.Decode(new byte[] { 0x41 }));
        Assert.Equal(string.Empty, transcoder.FlushIdle());
    }

    [Fact]
    public void EncodeUtf8_ProducesNoBomAndRoundTripsSupplementalCharacters()
    {
        Assert.Equal(new byte[] { 0x41 }, RxTranscoder.EncodeUtf8("A"));
        Assert.Equal(new byte[] { 0xF0, 0x9F, 0x98, 0x80 }, RxTranscoder.EncodeUtf8("😀"));
    }

    private static bool HasLoneSurrogate(string chunk)
    {
        for (var index = 0; index < chunk.Length; index++)
        {
            if (char.IsHighSurrogate(chunk[index]))
            {
                if (index + 1 >= chunk.Length || !char.IsLowSurrogate(chunk[index + 1]))
                {
                    return true;
                }

                index++;
            }
            else if (char.IsLowSurrogate(chunk[index]))
            {
                return true;
            }
        }

        return false;
    }

    private sealed class RecordingBufferWriter : IBufferWriter<char>
    {
        private char[] _buffer = new char[16];

        public List<string> Chunks { get; } = [];

        public void Advance(int count)
        {
            Chunks.Add(new string(_buffer, 0, count));
        }

        public Memory<char> GetMemory(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            return _buffer.AsMemory();
        }

        public Span<char> GetSpan(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            return _buffer;
        }

        private void EnsureCapacity(int sizeHint)
        {
            if (_buffer.Length < Math.Max(1, sizeHint))
            {
                _buffer = new char[Math.Max(1, sizeHint)];
            }
        }
    }
}
