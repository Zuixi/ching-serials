using System.Text;
using ChingSerials.Core.Processing;
using Xunit;

namespace ChingSerials.Core.Tests.Processing;

public sealed class PacketFramerTests
{
    private static readonly DateTimeOffset _t0 = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void DelimiterPacketFramer_SplitsMultipleLinesInOneChunk()
    {
        var framer = new DelimiterPacketFramer((byte)'\n', fallbackTimeoutMs: 100, maxFrameBytes: 4096);
        var frames = new List<(byte[] Bytes, DateTimeOffset Ts)>();

        framer.Feed("line1\nline2\r\nline3\n"u8, _t0, (data, ts) => frames.Add((data.ToArray(), ts)));

        Assert.False(framer.HasPendingData);
        Assert.Null(framer.NextFlushDelay);
        Assert.Equal(3, frames.Count);
        Assert.Equal("line1\n", Encoding.ASCII.GetString(frames[0].Bytes));
        Assert.Equal("line2\r\n", Encoding.ASCII.GetString(frames[1].Bytes));
        Assert.Equal("line3\n", Encoding.ASCII.GetString(frames[2].Bytes));
    }

    [Fact]
    public void DelimiterPacketFramer_JoinsFragmentedLinesAcrossChunksAndFlushesPrompt()
    {
        var framer = new DelimiterPacketFramer((byte)'\n', fallbackTimeoutMs: 100, maxFrameBytes: 4096);
        var frames = new List<(byte[] Bytes, DateTimeOffset Ts)>();

        framer.Feed("hel"u8, _t0, (data, ts) => frames.Add((data.ToArray(), ts)));
        framer.Feed("lo "u8, _t0.AddMilliseconds(5), (data, ts) => frames.Add((data.ToArray(), ts)));
        Assert.True(framer.HasPendingData);
        Assert.Equal(TimeSpan.FromMilliseconds(100), framer.NextFlushDelay);
        Assert.Empty(frames);

        framer.Feed("world\nprompt>"u8, _t0.AddMilliseconds(10), (data, ts) => frames.Add((data.ToArray(), ts)));
        Assert.Single(frames);
        Assert.Equal("hello world\n", Encoding.ASCII.GetString(frames[0].Bytes));
        Assert.Equal(_t0, frames[0].Ts);

        framer.Flush((data, ts) => frames.Add((data.ToArray(), ts)));
        Assert.Equal(2, frames.Count);
        Assert.Equal("prompt>", Encoding.ASCII.GetString(frames[1].Bytes));
        Assert.False(framer.HasPendingData);
    }

    [Fact]
    public void DelimiterPacketFramer_HandlesCrLfSplitAcrossTwoChunksWithoutBlankLinesOrDroppingCr()
    {
        var lfFramer = new DelimiterPacketFramer((byte)'\n');
        var lfFrames = new List<byte[]>();

        lfFramer.Feed("hello\r"u8, _t0, (data, _) => lfFrames.Add(data.ToArray()));
        lfFramer.Feed("\nworld\r\n"u8, _t0.AddMilliseconds(1), (data, _) => lfFrames.Add(data.ToArray()));

        Assert.Equal(2, lfFrames.Count);
        Assert.Equal("hello\r\n"u8.ToArray(), lfFrames[0]);
        Assert.Equal("world\r\n"u8.ToArray(), lfFrames[1]);

        var crFramer = new DelimiterPacketFramer((byte)'\r');
        var crFrames = new List<byte[]>();

        crFramer.Feed("hello\r"u8, _t0, (data, _) => crFrames.Add(data.ToArray()));
        crFramer.Feed("\nworld\r"u8, _t0.AddMilliseconds(1), (data, _) => crFrames.Add(data.ToArray()));
        crFramer.Flush((data, _) => crFrames.Add(data.ToArray()));

        Assert.Equal(2, crFrames.Count);
        Assert.Equal("hello\r\n"u8.ToArray(), crFrames[0]);
        Assert.Equal("world\r"u8.ToArray(), crFrames[1]);
    }

    [Fact]
    public void DelimiterPacketFramer_ForceSplitsAtMaxFrameBytes()
    {
        var framer = new DelimiterPacketFramer((byte)'\n', fallbackTimeoutMs: 100, maxFrameBytes: 4);
        var frames = new List<byte[]>();

        framer.Feed("ABCDEFGH"u8, _t0, (data, _) => frames.Add(data.ToArray()));

        Assert.Equal(2, frames.Count);
        Assert.Equal("ABCD"u8.ToArray(), frames[0]);
        Assert.Equal("EFGH"u8.ToArray(), frames[1]);
        Assert.False(framer.HasPendingData);
    }

    [Fact]
    public void IdleTimeoutPacketFramer_CoalescesChunksAndEmitsOnFlushOrMaxBytes()
    {
        var framer = new IdleTimeoutPacketFramer(idleTimeoutMs: 20, maxFrameBytes: 8);
        var frames = new List<(byte[] Bytes, DateTimeOffset Ts)>();

        framer.Feed(new byte[] { 0x01, 0x03 }, _t0, (data, ts) => frames.Add((data.ToArray(), ts)));
        framer.Feed(new byte[] { 0x00, 0x00, 0x00, 0x02 }, _t0.AddMilliseconds(5), (data, ts) => frames.Add((data.ToArray(), ts)));

        Assert.True(framer.HasPendingData);
        Assert.Equal(TimeSpan.FromMilliseconds(20), framer.NextFlushDelay);
        Assert.Empty(frames);

        framer.Flush((data, ts) => frames.Add((data.ToArray(), ts)));
        Assert.Single(frames);
        Assert.Equal(new byte[] { 0x01, 0x03, 0x00, 0x00, 0x00, 0x02 }, frames[0].Bytes);
        Assert.Equal(_t0, frames[0].Ts);

        // Force-split when exceeding MaxFrameBytes (8)
        framer.Feed(new byte[10], _t0.AddMilliseconds(50), (data, ts) => frames.Add((data.ToArray(), ts)));
        Assert.Equal(2, frames.Count);
        Assert.Equal(8, frames[1].Bytes.Length);
        Assert.True(framer.HasPendingData);
    }

    [Fact]
    public void ImmediatePacketFramer_EmitsEveryNonEmptyChunkImmediately()
    {
        var framer = new ImmediatePacketFramer(maxFrameBytes: 4);
        var frames = new List<byte[]>();

        framer.Feed(new byte[] { 1, 2, 3, 4, 5 }, _t0, (data, _) => frames.Add(data.ToArray()));

        Assert.False(framer.HasPendingData);
        Assert.Null(framer.NextFlushDelay);
        Assert.Equal(2, frames.Count);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, frames[0]);
        Assert.Equal(new byte[] { 5 }, frames[1]);
    }

    [Fact]
    public void PacketFramerFactory_ResolvesAutoModeBasedOnReceiveViewMode()
    {
        var autoOptions = new FramingOptions(FramingMode.Auto);

        Assert.IsType<DelimiterPacketFramer>(PacketFramerFactory.Create(autoOptions, ReceiveViewMode.Text));
        Assert.IsType<IdleTimeoutPacketFramer>(PacketFramerFactory.Create(autoOptions, ReceiveViewMode.Hex));
        Assert.IsType<IdleTimeoutPacketFramer>(PacketFramerFactory.Create(autoOptions, ReceiveViewMode.HexAscii));

        Assert.IsType<ImmediatePacketFramer>(
            PacketFramerFactory.Create(new FramingOptions(FramingMode.Immediate), ReceiveViewMode.Text));
        Assert.IsType<DelimiterPacketFramer>(
            PacketFramerFactory.Create(new FramingOptions(FramingMode.Delimiter), ReceiveViewMode.Hex));
        Assert.IsType<IdleTimeoutPacketFramer>(
            PacketFramerFactory.Create(new FramingOptions(FramingMode.IdleTimeout), ReceiveViewMode.Text));
    }
}
