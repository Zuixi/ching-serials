using System.Buffers.Binary;
using ChingSerials.Core.Waveform;
using Xunit;

namespace ChingSerials.Core.Tests.Waveform;

public sealed class JustFloatWaveformParserTests
{
    private static readonly byte[] _tail = [0x00, 0x00, 0x80, 0x7F];

    [Fact]
    public void Feed_DecodesValidCoalescedByteByByteAndEmbeddedNewlineFrames()
    {
        var parser = new JustFloatWaveformParser();
        var options = new WaveformParserOptions(Protocol: WaveformProtocolKind.JustFloat);
        var rows = new List<ParsedChannelValue[]>();

        // Float with an embedded 0x0A byte in its little-endian representation (0x41200A0A ~= 10.00245f).
        var floatWith0A = BitConverter.Int32BitsToSingle(0x41200A0A);
        var frame1 = EncodeFrame(1.5f, -2.25f, floatWith0A, 42.5f);
        var frame2 = EncodeFrame(10.0f, 20.0f);

        // Coalesced feed
        var combined = new byte[frame1.Length + frame2.Length];
        Buffer.BlockCopy(frame1, 0, combined, 0, frame1.Length);
        Buffer.BlockCopy(frame2, 0, combined, frame1.Length, frame2.Length);

        parser.Feed(combined, 1.0, options, (vals, _) => rows.Add(vals.ToArray()));

        Assert.Equal(2, rows.Count);
        Assert.Equal(4, rows[0].Length);
        Assert.Equal(1.5, rows[0][0].Value, precision: 5);
        Assert.Equal(-2.25, rows[0][1].Value, precision: 5);
        Assert.Equal(floatWith0A, rows[0][2].Value, precision: 5);
        Assert.Equal(42.5, rows[0][3].Value, precision: 5);
        Assert.Equal(2, rows[1].Length);
        Assert.Equal(10.0, rows[1][0].Value, precision: 5);
        Assert.Equal(20.0, rows[1][1].Value, precision: 5);

        // Byte-by-byte split feed
        rows.Clear();
        for (var i = 0; i < frame1.Length; i++)
        {
            parser.Feed(frame1.AsSpan(i, 1), 2.0, options, (vals, _) => rows.Add(vals.ToArray()));
        }

        Assert.Single(rows);
        Assert.Equal(42.5, rows[0][3].Value, precision: 5);
        Assert.Equal(0, parser.ResyncCount);
    }

    [Fact]
    public void Feed_UnalignedOrOversizedTail_DiscardsThroughTailAndDecodesNextFrameCleanly()
    {
        var parser = new JustFloatWaveformParser();
        var options = new WaveformParserOptions(Protocol: WaveformProtocolKind.JustFloat);
        var rows = new List<ParsedChannelValue[]>();

        // Case 1: unaligned tail at tailPos == 5
        var unaligned = new byte[] { 0x11, 0x22, 0x33, 0x44, 0x55 }.Concat(_tail).ToArray();
        var valid = EncodeFrame(3.5f, 7.25f);
        parser.Feed(unaligned.Concat(valid).ToArray(), 1.0, options, (vals, _) => rows.Add(vals.ToArray()));

        Assert.Single(rows);
        Assert.Equal([3.5, 7.25], rows[0].Select(static v => v.Value));
        Assert.Equal(1, parser.ResyncCount);

        // Case 2: oversized tail at tailPos == 68 (17 floats > MaxChannels=16)
        rows.Clear();
        var oversized = new byte[68].Concat(_tail).Concat(valid).ToArray();
        parser.Feed(oversized, 2.0, options, (vals, _) => rows.Add(vals.ToArray()));

        Assert.Single(rows);
        Assert.Equal([3.5, 7.25], rows[0].Select(static v => v.Value));
        Assert.Equal(2, parser.ResyncCount);
    }

    [Fact]
    public void Feed_FrameContainingAnyNonFiniteFloat_RejectsEntireFrame()
    {
        var parser = new JustFloatWaveformParser();
        var options = new WaveformParserOptions(Protocol: WaveformProtocolKind.JustFloat);
        var rows = new List<ParsedChannelValue[]>();

        var badFrame = EncodeFrame(1.0f, float.NaN, 3.0f);
        var goodFrame = EncodeFrame(4.0f, 5.0f, 6.0f);

        parser.Feed(badFrame.Concat(goodFrame).ToArray(), 1.0, options, (vals, _) => rows.Add(vals.ToArray()));

        Assert.Single(rows);
        Assert.Equal([4.0, 5.0, 6.0], rows[0].Select(static v => v.Value));
        Assert.Equal(1, parser.RejectedNonFiniteCount);
    }

    [Fact]
    public void OnStreamDiscontinuity_SkipsPostGapTailFragment_WhereasResetPreservesFirstValidFrame()
    {
        var parser = new JustFloatWaveformParser();
        var options = new WaveformParserOptions(Protocol: WaveformProtocolKind.JustFloat);
        var rows = new List<ParsedChannelValue[]>();

        var valid1 = EncodeFrame(1.0f, 2.0f);
        var valid2 = EncodeFrame(9.0f, 10.0f);

        // Pre-gap partial bytes followed by OnStreamDiscontinuity()
        parser.Feed(valid1.AsSpan(0, 5), 1.0, options, (vals, _) => rows.Add(vals.ToArray()));
        parser.OnStreamDiscontinuity();

        // Post-gap tail fragment (even if it looks like a 4-byte aligned frame!) must be discarded through its tail.
        var postGapFragment = EncodeFrame(999.0f);
        parser.Feed(postGapFragment.Concat(valid2).ToArray(), 2.0, options, (vals, _) => rows.Add(vals.ToArray()));

        Assert.Single(rows);
        Assert.Equal([9.0, 10.0], rows[0].Select(static v => v.Value));
        Assert.Equal(1, parser.ResyncCount);

        // Clean Reset(): discards partial bytes without swallowing the next valid frame.
        rows.Clear();
        parser.Feed(valid1.AsSpan(0, 5), 3.0, options, (vals, _) => rows.Add(vals.ToArray()));
        parser.Reset();
        parser.Feed(valid1, 4.0, options, (vals, _) => rows.Add(vals.ToArray()));

        Assert.Single(rows);
        Assert.Equal([1.0, 2.0], rows[0].Select(static v => v.Value));
        Assert.Equal(1, parser.ResyncCount);
    }

    [Fact]
    public void Feed_HandlesPayloadsLargerThan8KbAndStraddlingOverflowTailSafely()
    {
        var parser = new JustFloatWaveformParser();
        var options = new WaveformParserOptions(Protocol: WaveformProtocolKind.JustFloat);
        var rows = new List<ParsedChannelValue[]>();

        // 8190 bytes of noise + tail straddling the 8192 boundary (2 bytes before 8192, 2 bytes after) + valid frame.
        var noisePrefix = Enumerable.Repeat((byte)0x11, 8190).ToArray();
        var valid = EncodeFrame(12.5f, 25.0f);
        var hugePayload = noisePrefix.Concat(_tail).Concat(valid).ToArray();

        parser.Feed(hugePayload, 1.0, options, (vals, _) => rows.Add(vals.ToArray()));

        Assert.Single(rows);
        Assert.Equal([12.5, 25.0], rows[0].Select(static v => v.Value));
        Assert.True(parser.ResyncCount >= 2);
    }

    [Fact]
    public void Feed_OverflowWith4ByteAlignedNoiseBeforeTail_DoesNotEmitPhantomFrame()
    {
        var parser = new JustFloatWaveformParser();
        var options = new WaveformParserOptions(Protocol: WaveformProtocolKind.JustFloat);
        var rows = new List<ParsedChannelValue[]>();

        // 8192 bytes fill buffer -> RetainTailOverlapOnOverflow keeps 3 bytes [0x11, 0x11, 0x11].
        // Adding 1 more 0x11 byte + tail forms 4 bytes [0x11, 0x11, 0x11, 0x11] before tail (a finite float!)
        // which MUST be discarded via _awaitingResyncTail rather than emitted as a phantom frame.
        var noisePrefix = Enumerable.Repeat((byte)0x11, 8193).ToArray();
        var valid = EncodeFrame(5.5f, -6.25f);
        var payload = noisePrefix.Concat(_tail).Concat(valid).ToArray();

        parser.Feed(payload, 1.0, options, (vals, _) => rows.Add(vals.ToArray()));

        Assert.Single(rows);
        Assert.Equal([5.5, -6.25], rows[0].Select(static v => v.Value));
        Assert.Equal(2, parser.ResyncCount);
    }

    private static byte[] EncodeFrame(params float[] values)
    {
        var bytes = new byte[(values.Length * sizeof(float)) + _tail.Length];
        for (var i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * sizeof(float), sizeof(float)), values[i]);
        }

        Buffer.BlockCopy(_tail, 0, bytes, values.Length * sizeof(float), _tail.Length);
        return bytes;
    }
}
