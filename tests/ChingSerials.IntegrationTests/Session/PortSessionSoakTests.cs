using System.Diagnostics;
using System.Text;
using ChingSerials.Core;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Session;
using ChingSerials.Core.Transport;
using Xunit;

namespace ChingSerials.IntegrationTests.Session;

public sealed class PortSessionSoakTests
{
    [Fact]
    public async Task LoopbackSoak_At921600Equivalent_MaintainsFlatMemoryAndZeroDroppedTapFrames()
    {
        const int maxFrames = 2_000;
        const long maxTotalBytes = 512L * 1024;
        const int firstPhaseLines = 6_000;
        const int secondPhaseLines = 14_000;
        const int totalLines = firstPhaseLines + secondPhaseLines;

        var transport = new LoopbackSerialTransport { EchoWrites = false };
        var discovery = new NoOpDiscoveryService();
        var store = new RawFrameStore(maxFrames: maxFrames, maxTotalBytes: maxTotalBytes);

        await using var session = new PortSession(
            new FixedTransportFactory(transport),
            discovery,
            new ChecksumRegistry(),
            store,
            rawChannelCapacity: 512);

        var countingTap = new CountingRxTap();
        session.AttachTap(countingTap);
        session.UpdateFraming(new FramingOptions(FramingMode.Delimiter, DelimiterByte: (byte)'\n'), ReceiveViewMode.Text);

        var port = CreateDescriptor("COM99");
        await session.ConnectAsync(port, new SerialConfig(BaudRate: 921600));

        var lineBytes = Encoding.ASCII.GetBytes("SOAK-921600-PAYLOAD-0123456789ABCDEF-0123456789ABCDEF-0123456789ABCDEF\n");
        var totalExpectedBytes = (long)totalLines * lineBytes.Length;

        var sw = Stopwatch.StartNew();

        // Phase 1: Fill RawFrameStore past capacity to establish steady-state plateau.
        await InjectLinesAsync(transport, lineBytes, firstPhaseLines, batchSize: 48);
        await WaitUntilAsync(() => countingTap.RxFrames >= firstPhaseLines, timeoutMs: 15_000);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var plateauHeapBytes = GC.GetTotalMemory(forceFullCollection: true);

        // Phase 2: Stream >2x more traffic (paced above 921600 baud) and verify flat heap + 0 drops.
        await InjectLinesAsync(transport, lineBytes, secondPhaseLines, batchSize: 48);
        await WaitUntilAsync(() => countingTap.RxFrames >= totalLines, timeoutMs: 20_000);
        sw.Stop();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var finalHeapBytes = GC.GetTotalMemory(forceFullCollection: true);

        var throughputBytesPerSec = totalExpectedBytes / Math.Max(0.001, sw.Elapsed.TotalSeconds);

        Assert.Equal(totalLines, countingTap.RxFrames);
        Assert.Equal(totalExpectedBytes, countingTap.RxBytes);
        Assert.Equal(0, countingTap.DataLossMarkers);
        Assert.True(store.Count <= maxFrames);
        Assert.True(store.TotalBytes <= maxTotalBytes);
        Assert.True(store.EvictedFrameCount >= totalLines - maxFrames);
        Assert.True(throughputBytesPerSec >= 90_000, $"Expected >= 90 KB/s throughput, got {throughputBytesPerSec:F0} B/s.");

        // Heap growth after reaching RawFrameStore plateau must stay bounded (well under 8 MB noise margin).
        var heapDelta = finalHeapBytes - plateauHeapBytes;
        Assert.True(
            heapDelta < 8L * 1024 * 1024,
            $"Managed heap grew unexpectedly after plateau: plateau={plateauHeapBytes:N0}, final={finalHeapBytes:N0}, delta={heapDelta:N0}.");
    }

    [Com0ComFact]
    public async Task Com0ComEndToEnd_FramingAndCrc16ModbusRoundTrip_Succeeds()
    {
        var portA = Environment.GetEnvironmentVariable(Com0ComFactAttribute.PortAEnvVar)!;
        var portB = Environment.GetEnvironmentVariable(Com0ComFactAttribute.PortBEnvVar)!;

        using var discovery = new Win32PortDiscoveryService();
        var transportFactory = new SerialPortStreamTransportFactory();
        var checksumRegistry = new ChecksumRegistry();

        await using var sessionA = new PortSession(transportFactory, discovery, checksumRegistry);
        await using var sessionB = new PortSession(transportFactory, discovery, checksumRegistry);

        sessionB.UpdateFraming(new FramingOptions(FramingMode.IdleTimeout, IdleTimeoutMs: 30), ReceiveViewMode.Hex);

        await sessionA.ConnectAsync(CreateDescriptor(portA), new SerialConfig(BaudRate: 115200));
        await sessionB.ConnectAsync(CreateDescriptor(portB), new SerialConfig(BaudRate: 115200));

        await sessionA.SendAsync(new SendRequest(
            RawInput: "01 03 00 00 00 02",
            Format: PayloadFormat.Hex,
            ChecksumProviderId: "crc16-modbus"));

        await WaitUntilAsync(() =>
            sessionB.Frames.SnapshotAll().Any(static f => f.Direction == FrameDirection.Rx),
            timeoutMs: 5_000);

        var rxPayload = sessionB.Frames.SnapshotAll()
            .Where(static f => f.Direction == FrameDirection.Rx)
            .SelectMany(static f => f.Payload.ToArray())
            .ToArray();

        Assert.Equal(new byte[] { 0x01, 0x03, 0x00, 0x00, 0x00, 0x02, 0xC4, 0x0B }, rxPayload);
    }

    [Com0ComFact]
    public async Task Com0ComEndToEnd_OpeningOccupiedPort_ReportsPortBusy()
    {
        var portA = Environment.GetEnvironmentVariable(Com0ComFactAttribute.PortAEnvVar)!;

        using var discovery = new Win32PortDiscoveryService();
        var transportFactory = new SerialPortStreamTransportFactory();
        var checksumRegistry = new ChecksumRegistry();

        await using var first = new PortSession(transportFactory, discovery, checksumRegistry);
        await using var second = new PortSession(transportFactory, discovery, checksumRegistry);

        SerialErrorKind? reportedError = null;
        second.ErrorOccurred += (_, e) => reportedError = e.Kind;

        await first.ConnectAsync(CreateDescriptor(portA), new SerialConfig());

        var ex = await Assert.ThrowsAsync<SerialTransportException>(() =>
            second.ConnectAsync(CreateDescriptor(portA), new SerialConfig()));

        Assert.Equal(SerialErrorKind.PortBusy, ex.Kind);
        Assert.Equal(SerialErrorKind.PortBusy, reportedError);
        Assert.Equal(SessionState.Disconnected, second.State);
    }

    private static async Task InjectLinesAsync(
        LoopbackSerialTransport transport,
        byte[] lineBytes,
        int lineCount,
        int batchSize)
    {
        var remaining = lineCount;
        var chunksSent = 0;

        while (remaining > 0)
        {
            var count = Math.Min(batchSize, remaining);
            var batch = new byte[count * lineBytes.Length];
            for (var i = 0; i < count; i++)
            {
                Buffer.BlockCopy(lineBytes, 0, batch, i * lineBytes.Length, lineBytes.Length);
            }

            transport.InjectRx(batch);
            remaining -= count;
            chunksSent++;

            // Pace modestly (~5-10 MB/s, >50x 921600 baud) so loopback doesn't burst infinitely faster than OS UARTs.
            if ((chunksSent & 0x1F) == 0)
            {
                await Task.Delay(1);
            }
        }
    }

    private static PortDescriptor CreateDescriptor(string portName) =>
        new(
            portName,
            $"Virtual ({portName})",
            "Virtual",
            "Virtual",
            "Test",
            "Test",
            null,
            false,
            new DeviceIdentity($"port:{portName}", DeviceIdentityConfidence.PortNameOnly, null, null, null, null, null));

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException($"Condition not met within {timeoutMs} ms.");
            }

            await Task.Delay(10);
        }
    }

    private sealed class FixedTransportFactory(ISerialTransport transport) : ISerialTransportFactory
    {
        public ISerialTransport Create() => transport;
    }

    private sealed class NoOpDiscoveryService : IPortDiscoveryService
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

    private sealed class CountingRxTap : ISessionTap
    {
        private long _rxFrames;
        private long _rxBytes;
        private long _dataLossMarkers;

        public string Id => "soak.counter";

        public bool IsEnabled { get; set; } = true;

        public long RxFrames => Interlocked.Read(ref _rxFrames);

        public long RxBytes => Interlocked.Read(ref _rxBytes);

        public long DataLossMarkers => Interlocked.Read(ref _dataLossMarkers);

        public void OnFrame(in DataFrame frame)
        {
            if (frame.Direction == FrameDirection.Rx)
            {
                Interlocked.Increment(ref _rxFrames);
                Interlocked.Add(ref _rxBytes, frame.Payload.Length);
            }
            else if (frame.Direction == FrameDirection.Marker)
            {
                var text = Encoding.UTF8.GetString(frame.Payload.Span);
                if (text.StartsWith("marker:data_loss:", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref _dataLossMarkers);
                }
            }
        }
    }
}
