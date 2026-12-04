using System.Text;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Session;
using ChingSerials.Core.Transport;
using Xunit;

namespace ChingSerials.Core.Tests.Session;

/// <summary>
/// ADR-0011 §3.5: Bus Monitor markers keep their provenance through the merged store, and
/// <see cref="BusMonitorSession.AppendMarker"/> never touches either transport.
/// </summary>
public sealed partial class BusMonitorSessionTests
{
    [Fact]
    public async Task AppendMarker_CommitsToMergedStoreWithOrigin_AndNeverWritesToTransports()
    {
        var transportA = new LoopbackSerialTransport { EchoWrites = false };
        var transportB = new LoopbackSerialTransport { EchoWrites = false };
        var factory = new QueueTransportFactory(transportA, transportB);
        var discovery = new FakeDiscoveryService();
        await using var monitor = new BusMonitorSession(factory, discovery, new ChecksumRegistry());
        var tap = new RecordingTap("test.origin-merged");
        monitor.AttachTap(tap);

        await monitor.StartAsync(CreateOptions(
            CreatePort("COM5", "usb:10C4:EA60:sn:ORGA"),
            CreatePort("COM6", "usb:10C4:EA60:sn:ORGB")));

        monitor.AppendMarker("marker:agent_note:hello", FrameOrigin.Mcp);

        var merged = Assert.Single(
            monitor.Frames.SnapshotAll(),
            static f => f.Direction == FrameDirection.Marker
                && Encoding.UTF8.GetString(f.Payload.Span) == "marker:agent_note:hello");
        Assert.Equal(FrameOrigin.Mcp, merged.Origin);
        Assert.Equal(BusChannelIds.Default, merged.ChannelId);

        Assert.Contains(
            tap.Frames,
            static f => f.Direction == FrameDirection.Marker && f.Origin == FrameOrigin.Mcp);

        Assert.Empty(transportA.GetWrittenChunksSnapshot());
        Assert.Empty(transportB.GetWrittenChunksSnapshot());
    }

    [Fact]
    public async Task EmitMergedFrame_CopiesSourceOrigin_FromChannelMarker()
    {
        var transportA = new LoopbackSerialTransport { EchoWrites = false };
        var transportB = new LoopbackSerialTransport { EchoWrites = false };
        var factory = new QueueTransportFactory(transportA, transportB);
        var discovery = new FakeDiscoveryService();
        await using var monitor = new BusMonitorSession(factory, discovery, new ChecksumRegistry());

        await monitor.StartAsync(CreateOptions(
            CreatePort("COM5", "usb:10C4:EA60:sn:ORGC"),
            CreatePort("COM6", "usb:10C4:EA60:sn:ORGD")));

        monitor.InternalSessionA.AppendMarker("marker:agent_note:from-a", FrameOrigin.Mcp);

        var merged = Assert.Single(
            monitor.Frames.SnapshotAll(),
            static f => Encoding.UTF8.GetString(f.Payload.Span) == "marker:agent_note:from-a");
        Assert.Equal(FrameOrigin.Mcp, merged.Origin);
        Assert.Equal(BusChannelIds.ChannelA, merged.ChannelId);
    }
}
