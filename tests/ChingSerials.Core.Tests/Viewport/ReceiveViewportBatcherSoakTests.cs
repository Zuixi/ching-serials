using System.Text;
using ChingSerials.App.Blocks.ReceiveViewport;
using ChingSerials.App.Shell;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Session;
using ChingSerials.Core.Transport;
using Xunit;

namespace ChingSerials.Core.Tests.Viewport;

public sealed class ReceiveViewportBatcherSoakTests
{
    [Fact]
    public async Task HighThroughput921600LoopbackFlood_BatcherStaysBoundedAndSwitchesModesLosslessly()
    {
        var loopback = new LoopbackSerialTransport { EchoWrites = false };
        var port = new PortDescriptor(
            PortName: "DEMO-LOOPBACK",
            FriendlyName: "Loopback 921600",
            DisplayName: "DEMO-LOOPBACK · Loopback 921600",
            Description: null,
            Manufacturer: null,
            DriverName: null,
            DeviceInstanceId: null,
            IsUsb: true,
            Identity: new DeviceIdentity("demo:soak", DeviceIdentityConfidence.SerialNumber, null, null, "SOAK", null, null));

        await using var session = new PortSession(
            new SingleFactory(loopback),
            new StubDiscovery(),
            new ChecksumRegistry(),
            new RawFrameStore(maxFrames: 2000));

        await session.ConnectAsync(port, new SerialConfig(BaudRate: 921600));

        var pump = new FrameBatchPumpEngine();
        var display = new DisplayOptions(ViewMode: ReceiveViewMode.Text, Encoding: TextEncodingKind.Utf8);
        var rendered = new List<RenderedFrameItem>(2000);
        var tickScratch = new List<RenderedFrameItem>(500);

        // Simulate 1.5 seconds of 921600 baud flood (~92 KB/s = ~138 KB total across 150 ticks of 920 bytes)
        var linePayload = Encoding.UTF8.GetBytes("SEQ=0123456789 TEMP=42.5C STATUS=OK\n");
        for (var burst = 0; burst < 150; burst++)
        {
            var chunk = new byte[linePayload.Length * 25];
            for (var i = 0; i < 25; i++)
            {
                Buffer.BlockCopy(linePayload, 0, chunk, i * linePayload.Length, linePayload.Length);
            }

            loopback.InjectRx(chunk);

            // Simulate 33ms UI batcher polling every 3 bursts
            if (burst % 3 == 0)
            {
                var tick = pump.PullDelta(session.Frames, display, CompiledSearchFilter.Empty, tickScratch);
                if (tick.WasReset)
                {
                    rendered.Clear();
                }

                rendered.AddRange(tickScratch);
                if (rendered.Count > 2000)
                {
                    rendered.RemoveRange(0, rendered.Count - 2000);
                }
            }
        }

        // Wait briefly for pipeline to drain remaining bytes into RawFrameStore
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (session.Frames.LatestSequenceId < 3500 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        // Final drain via batcher
        for (var pass = 0; pass < 10; pass++)
        {
            var tick = pump.PullDelta(session.Frames, display, CompiledSearchFilter.Empty, tickScratch);
            if (!tick.WasReset && tick.AddedCount == 0)
            {
                break;
            }

            if (tick.WasReset)
            {
                rendered.Clear();
            }

            rendered.AddRange(tickScratch);
            if (rendered.Count > 2000)
            {
                rendered.RemoveRange(0, rendered.Count - 2000);
            }
        }

        Assert.True(session.Frames.Count <= 2000);
        Assert.True(session.Frames.EvictedFrameCount > 0);
        Assert.Equal(session.Frames.LatestSequenceId, pump.LastRenderedSequenceId);

        // Verify lossless re-projection across Text -> HEX -> HEX+ASCII -> GBK
        var snapshot = session.Frames.SnapshotAll();
        var asHex = FrameViewProjector.ProjectAll(snapshot, display with { ViewMode = ReceiveViewMode.Hex }, CompiledSearchFilter.Empty);
        var asHexAscii = FrameViewProjector.ProjectAll(snapshot, display with { ViewMode = ReceiveViewMode.HexAscii }, CompiledSearchFilter.Empty);
        var asGbk = FrameViewProjector.ProjectAll(snapshot, display with { ViewMode = ReceiveViewMode.Text, Encoding = TextEncodingKind.Gbk }, CompiledSearchFilter.Empty);

        Assert.Equal(snapshot.Count, asHex.Count);
        Assert.Equal(snapshot.Count, asHexAscii.Count);
        Assert.Equal(snapshot.Count, asGbk.Count);
        Assert.Contains("53 45 51 3D", asHex[^1].PlainText, StringComparison.Ordinal);
        Assert.Contains("SEQ=0123456789", asGbk[^1].PlainText, StringComparison.Ordinal);
    }

    private sealed class SingleFactory(ISerialTransport transport) : ISerialTransportFactory
    {
        public ISerialTransport Create() => transport;
    }

    private sealed class StubDiscovery : IPortDiscoveryService
    {
        public event EventHandler<PortsChangedEventArgs>? PortsChanged
        {
            add { }
            remove { }
        }

        public IReadOnlyList<PortDescriptor> GetPorts() => [];

        public void StartWatching()
        {
        }

        public void StopWatching()
        {
        }

        public void Dispose()
        {
        }
    }
}
