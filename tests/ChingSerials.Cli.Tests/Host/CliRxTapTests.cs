using System.Text;
using ChingSerials.Cli.Cli.Host;
using ChingSerials.Core;
using Xunit;

namespace ChingSerials.Cli.Tests.Host;

public sealed class CliRxTapTests
{
    [Fact]
    public void RxAndMarkerFrames_RxArrivesInOrderWithMonotonicOffsets()
    {
        var wakeCalls = 0;
        var tap = new CliRxTap(() => wakeCalls++);

        FeedRx(tap, "ab");
        FeedMarker(tap, "marker:device_removed:COM5");
        FeedRx(tap, "c");

        Assert.True(tap.Reader.TryRead(out var first));
        Assert.True(tap.Reader.TryRead(out var second));
        Assert.Equal("ab", Encoding.UTF8.GetString(first.Payload.Span));
        Assert.Equal("c", Encoding.UTF8.GetString(second.Payload.Span));
        Assert.Equal(2, first.EndByteOffset);
        Assert.Equal(3, second.EndByteOffset);
        Assert.Equal(first.ChunkSeq + 1, second.ChunkSeq);
        Assert.Equal(0, wakeCalls);
        Assert.Equal(0, tap.UpstreamLossTotal);
    }

    [Fact]
    public void UpstreamLossMarkers_AccumulateAndWakeWithoutConsumingDataSlots()
    {
        var wakeCalls = 0;
        var tap = new CliRxTap(() => wakeCalls++);

        FeedMarker(tap, "marker:data_loss:5");
        FeedMarker(tap, "marker:data_loss:2");
        FeedMarker(tap, "marker:data_loss:not-a-number");

        Assert.Equal(8, tap.UpstreamLossTotal);
        Assert.Equal(3, wakeCalls);
        Assert.False(tap.Reader.TryRead(out _));
    }

    [Fact]
    public void MarkerFramesAfterChannelCompletion_AreTolerated()
    {
        var tap = new CliRxTap(static () => { });
        FeedRx(tap, "queued");
        tap.Complete();

        tap.OnFrame(new DataFrame(
            0,
            DateTimeOffset.UnixEpoch,
            FrameDirection.Marker,
            Encoding.UTF8.GetBytes("marker:device_removed:COM5")));
        tap.OnFrame(new DataFrame(
            0,
            DateTimeOffset.UnixEpoch,
            FrameDirection.Marker,
            Encoding.UTF8.GetBytes("marker:data_loss:3")));

        Assert.True(tap.Reader.TryRead(out var item));
        Assert.Equal("queued", Encoding.UTF8.GetString(item.Payload.Span));
        Assert.Equal(3, tap.UpstreamLossTotal);
    }

    private static void FeedRx(CliRxTap tap, string text) =>
        tap.OnFrame(new DataFrame(
            0,
            DateTimeOffset.UnixEpoch,
            FrameDirection.Rx,
            Encoding.UTF8.GetBytes(text)));

    private static void FeedMarker(CliRxTap tap, string marker) =>
        tap.OnFrame(new DataFrame(
            0,
            DateTimeOffset.UnixEpoch,
            FrameDirection.Marker,
            Encoding.UTF8.GetBytes(marker)));
}
