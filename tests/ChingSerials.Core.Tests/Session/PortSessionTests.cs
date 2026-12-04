using System.Text;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Session;
using ChingSerials.Core.Transport;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ChingSerials.Core.Tests.Session;

public sealed class PortSessionTests
{
    [Fact]
    public async Task Lifecycle_ConnectSendAndDisconnect_TransitionsCleanly()
    {
        var transport = new LoopbackSerialTransport { EchoWrites = false };
        var discovery = new FakeDiscoveryService();
        await using var session = CreateSession(transport, discovery);

        var states = new List<SessionState>();
        session.StateChanged += (_, e) => states.Add(e.NewState);

        var port = CreatePort("COM5", "usb:10C4:EA60:sn:UNIT1");
        await session.ConnectAsync(port, new SerialConfig());

        Assert.Equal(SessionState.Connected, session.State);
        Assert.Equal(port, session.CurrentPort);

        await session.DisconnectAsync();

        Assert.Equal(SessionState.Disconnected, session.State);
        Assert.Equal([SessionState.Connecting, SessionState.Connected, SessionState.Disconnected], states);
    }

    [Fact]
    public async Task TxPipeline_AppendsLineEndingAndCrc16ModbusAndRecordsTxFrame()
    {
        var transport = new LoopbackSerialTransport { EchoWrites = false };
        var discovery = new FakeDiscoveryService();
        await using var session = CreateSession(transport, discovery);

        var port = CreatePort("COM5", "usb:10C4:EA60:sn:TX1");
        await session.ConnectAsync(port, new SerialConfig());

        await session.SendAsync(new SendRequest(
            RawInput: "01 03 00 00 00 02",
            Format: PayloadFormat.Hex,
            LineEnding: LineEndingKind.None,
            ChecksumProviderId: "crc16-modbus"));

        var expectedModbus = new byte[] { 0x01, 0x03, 0x00, 0x00, 0x00, 0x02, 0xC4, 0x0B };
        var written = transport.GetWrittenChunksSnapshot();
        Assert.Single(written);
        Assert.Equal(expectedModbus, written[0]);

        var txFrames = session.Frames.SnapshotAll().Where(static f => f.Direction == FrameDirection.Tx).ToArray();
        Assert.Single(txFrames);
        Assert.Equal(expectedModbus, txFrames[0].Payload.ToArray());

        await session.SendAsync(new SendRequest(
            RawInput: "AT",
            Format: PayloadFormat.Text,
            Encoding: TextEncodingKind.Utf8,
            LineEnding: LineEndingKind.CrLf));

        var writtenAfterText = transport.GetWrittenChunksSnapshot();
        Assert.Equal(2, writtenAfterText.Count);
        Assert.Equal("AT\r\n"u8.ToArray(), writtenAfterText[1]);
    }

    [Fact]
    public async Task RxPipeline_FramesChunksAndFansOutToCustomTapAndSurvivesFaultyTap()
    {
        var transport = new LoopbackSerialTransport { EchoWrites = false };
        var discovery = new FakeDiscoveryService();
        await using var session = CreateSession(transport, discovery);

        var faultyTap = new ThrowingTap("test.faulty");
        var recordingTap = new RecordingTap("test.recorder");
        var errors = new List<SessionErrorEventArgs>();
        session.ErrorOccurred += (_, e) => errors.Add(e);

        session.AttachTap(faultyTap);
        session.AttachTap(recordingTap);

        await session.ConnectAsync(CreatePort("COM5", "usb:10C4:EA60:sn:RX1"), new SerialConfig());
        session.UpdateFraming(new FramingOptions(FramingMode.Auto), ReceiveViewMode.Text);

        transport.InjectRx("hello "u8.ToArray());
        transport.InjectRx("world\nsecond\n"u8.ToArray());

        await WaitUntilAsync(() => recordingTap.RxFrames.Count >= 2);

        Assert.Equal("hello world\n", Encoding.ASCII.GetString(recordingTap.RxFrames[0].Payload.ToArray()));
        Assert.Equal("second\n", Encoding.ASCII.GetString(recordingTap.RxFrames[1].Payload.ToArray()));
        Assert.True(errors.Count >= 2, "Faulty tap exception should be surfaced without breaking pipeline.");

        var storeRx = session.Frames.SnapshotAll().Where(static f => f.Direction == FrameDirection.Rx).ToArray();
        Assert.Equal(2, storeRx.Length);
    }

    [Fact]
    public async Task UnplugAndReplugOnDifferentComPort_AutoReconnectsByDeviceFingerprintAndRestoresPins()
    {
        var transports = new Queue<LoopbackSerialTransport>(
        [
            new LoopbackSerialTransport { EchoWrites = false },
            new LoopbackSerialTransport { EchoWrites = false },
        ]);
        var firstTransport = transports.Peek();
        var secondTransport = transports.ElementAt(1);

        var factory = new QueueTransportFactory(transports);
        var discovery = new FakeDiscoveryService();
        await using var session = new PortSession(
            factory,
            discovery,
            new ChecksumRegistry(),
            new RawFrameStore(),
            reconnectSettleDelay: TimeSpan.FromMilliseconds(10),
            reconnectBackoffDelays: [TimeSpan.FromMilliseconds(10)]);

        var reconnectingTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reconnectedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sawReconnecting = false;

        session.StateChanged += (_, e) =>
        {
            if (e.NewState == SessionState.Reconnecting)
            {
                sawReconnecting = true;
                reconnectingTcs.TrySetResult();
            }
            else if (sawReconnecting && e.NewState == SessionState.Connected)
            {
                reconnectedTcs.TrySetResult();
            }
        };

        var originalPort = CreatePort("COM5", "usb:10C4:EA60:sn:RECON1");
        await session.ConnectAsync(originalPort, new SerialConfig(BaudRate: 115200));
        session.SetDtr(true);

        // Simulate abrupt USB unplug.
        firstTransport.SimulateDeviceRemoved();
        await reconnectingTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(SessionState.Reconnecting, session.State);

        // Simulate device returning on a DIFFERENT COM port (COM9) with the same DeviceIdentity fingerprint.
        var repluggedPort = CreatePort("COM9", "usb:10C4:EA60:sn:RECON1");
        discovery.RaisePortsChanged([repluggedPort], added: [repluggedPort], removed: [originalPort]);

        await reconnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(SessionState.Connected, session.State);
        Assert.Equal("COM9", session.CurrentPort?.PortName);
        Assert.True(secondTransport.CurrentPins.Dtr);
    }

    [Fact]
    public async Task ManualDisconnectDuringReconnecting_CancelsReconnectCleanly()
    {
        var transport = new LoopbackSerialTransport { EchoWrites = false };
        var discovery = new FakeDiscoveryService();
        await using var session = CreateSession(transport, discovery);

        var reconnectingTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.StateChanged += (_, e) =>
        {
            if (e.NewState == SessionState.Reconnecting)
            {
                reconnectingTcs.TrySetResult();
            }
        };

        var port = CreatePort("COM5", "usb:10C4:EA60:sn:CANCEL1");
        await session.ConnectAsync(port, new SerialConfig());

        transport.SimulateDeviceRemoved();
        await reconnectingTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(SessionState.Reconnecting, session.State);

        await session.DisconnectAsync();
        Assert.Equal(SessionState.Disconnected, session.State);

        // Subsequent port arrival must NOT reconnect after manual disconnect.
        discovery.RaisePortsChanged([port], added: [port], removed: []);
        await Task.Delay(50);
        Assert.Equal(SessionState.Disconnected, session.State);
    }

    [Fact]
    public async Task SmartFramingSwitch_FlushesPendingBytesAndAdaptsToNewViewMode()
    {
        var transport = new LoopbackSerialTransport { EchoWrites = false };
        var discovery = new FakeDiscoveryService();
        await using var session = CreateSession(transport, discovery);

        var tap = new RecordingTap("test.framing");
        session.AttachTap(tap);

        await session.ConnectAsync(CreatePort("COM5", "usb:10C4:EA60:sn:FRM1"), new SerialConfig());
        session.UpdateFraming(new FramingOptions(FramingMode.Auto, IdleTimeoutMs: 25, TextFallbackTimeoutMs: 5000), ReceiveViewMode.Text);

        // Inject a partial text prompt without '\n'.
        transport.InjectRx("prompt>"u8.ToArray());
        await Task.Delay(30);

        // Switch view mode to HEX -> flushes pending text prompt immediately and switches to idle-timeout framing.
        session.UpdateFraming(new FramingOptions(FramingMode.Auto, IdleTimeoutMs: 25, TextFallbackTimeoutMs: 5000), ReceiveViewMode.Hex);

        await WaitUntilAsync(() => tap.RxFrames.Count >= 1);
        Assert.Equal("prompt>"u8.ToArray(), tap.RxFrames[0].Payload.ToArray());

        transport.InjectRx(new byte[] { 0x01, 0x03, 0x00, 0x02 });
        await WaitUntilAsync(() => tap.RxFrames.Count >= 2);
        Assert.Equal(new byte[] { 0x01, 0x03, 0x00, 0x02 }, tap.RxFrames[1].Payload.ToArray());
    }

    [Fact]
    public async Task ChannelOverflow_DropsOldestNeverBlocksReadLoopAndEmitsExactDataLossMarker()
    {
        var transport = new LoopbackSerialTransport { EchoWrites = false };
        var discovery = new FakeDiscoveryService();
        var releasePipeline = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pipelineStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var session = new PortSession(
            new SingleTransportFactory(transport),
            discovery,
            new ChecksumRegistry(),
            new RawFrameStore(),
            rawChannelCapacity: 2,
            beforePipelineReadHook: async ct =>
            {
                pipelineStarted.TrySetResult();
                await releasePipeline.Task.WaitAsync(ct);
            });

        session.UpdateFraming(new FramingOptions(FramingMode.Immediate), ReceiveViewMode.Hex);
        await session.ConnectAsync(CreatePort("COM5", "usb:10C4:EA60:sn:DROP1"), new SerialConfig());
        await pipelineStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Inject 5 chunks while pipeline is stalled (capacity = 2, so first 3 chunks totaling 60 bytes are dropped).
        transport.InjectRx(new byte[10]); // dropped
        transport.InjectRx(new byte[20]); // dropped
        transport.InjectRx(new byte[30]); // dropped
        transport.InjectRx(new byte[40]); // retained
        transport.InjectRx(new byte[50]); // retained

        // Give read loop time to push all 5 chunks into the bounded channel without blocking.
        await Task.Delay(50);

        releasePipeline.TrySetResult();

        await WaitUntilAsync(() =>
            session.Frames.SnapshotAll().Any(static f =>
                f.Direction == FrameDirection.Marker
                && Encoding.UTF8.GetString(f.Payload.Span).StartsWith("marker:data_loss:", StringComparison.Ordinal)));

        var markers = session.Frames.SnapshotAll()
            .Where(static f => f.Direction == FrameDirection.Marker)
            .Select(static f => Encoding.UTF8.GetString(f.Payload.Span))
            .ToArray();

        Assert.Contains("marker:data_loss:60", markers);
    }

    [Fact]
    public async Task SendAsync_WhenDisconnected_ThrowsPortNotFound()
    {
        var transport = new LoopbackSerialTransport();
        var discovery = new FakeDiscoveryService();
        await using var session = CreateSession(transport, discovery);

        var ex = await Assert.ThrowsAsync<SerialTransportException>(() =>
            session.SendAsync(new SendRequest("AT", PayloadFormat.Text)));

        Assert.Equal(SerialErrorKind.PortNotFound, ex.Kind);
    }

    [Fact]
    public async Task AddChingSerialsCore_RegistersAllCoreServicesAndCreatesTransientSessions()
    {
        var services = new ServiceCollection();
        services.AddChingSerialsCore();

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true,
        });

        Assert.NotNull(provider.GetRequiredService<IPortDiscoveryService>());
        Assert.NotNull(provider.GetRequiredService<ISerialTransportFactory>());
        Assert.NotNull(provider.GetRequiredService<IChecksumRegistry>());

        var sessionA = provider.GetRequiredService<IPortSession>();
        var sessionB = provider.GetRequiredService<IPortSession>();
        Assert.NotSame(sessionA, sessionB);

        await sessionA.DisposeAsync();
        await sessionB.DisposeAsync();
    }

    [Fact]
    public async Task UnplugRacingWithDisconnectSwitchAndDispose_NeverDeadlocks()
    {
        for (var i = 0; i < 30; i++)
        {
            var transports = new Queue<LoopbackSerialTransport>(
            [
                new LoopbackSerialTransport { EchoWrites = false },
                new LoopbackSerialTransport { EchoWrites = false },
            ]);
            var activeTransport = transports.Peek();
            var discovery = new FakeDiscoveryService();
            var session = new PortSession(
                new QueueTransportFactory(transports),
                discovery,
                new ChecksumRegistry(),
                new RawFrameStore(),
                reconnectSettleDelay: TimeSpan.FromMilliseconds(5),
                reconnectBackoffDelays: [TimeSpan.FromMilliseconds(5)]);

            var port1 = CreatePort("COM5", $"usb:10C4:EA60:sn:RACE{i}");
            var port2 = CreatePort("COM6", $"usb:10C4:EA60:sn:ALT{i}");
            await session.ConnectAsync(port1, new SerialConfig());

            var unplugTask = Task.Run(() => activeTransport.SimulateDeviceRemoved());
            Task competingTask = (i % 3) switch
            {
                0 => Task.Run(() => session.DisconnectAsync()),
                1 => Task.Run(() => session.ConnectAsync(port2, new SerialConfig())),
                _ => Task.Run(() => session.DisposeAsync().AsTask()),
            };

            await Task.WhenAll(unplugTask, competingTask).WaitAsync(TimeSpan.FromSeconds(5));
            await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(session.HasActiveFramingWakeCts);
        }
    }

    [Fact]
    public async Task ConcurrentRxAndTxEmitters_PreserveStrictSequenceOrderAndCopySinceNeverSkipsFrames()
    {
        var transport = new LoopbackSerialTransport { EchoWrites = true };
        var discovery = new FakeDiscoveryService();
        var store = new RawFrameStore(maxFrames: 5_000, maxTotalBytes: 8L * 1024 * 1024);

        await using var session = new PortSession(
            new SingleTransportFactory(transport),
            discovery,
            new ChecksumRegistry(),
            store);

        session.UpdateFraming(new FramingOptions(FramingMode.Immediate), ReceiveViewMode.Hex);
        await session.ConnectAsync(CreatePort("COM5", "usb:10C4:EA60:sn:ORD1"), new SerialConfig());

        const int senders = 2;
        const int packetsPerSender = 200;
        const int packetSize = 2;
        const int expectedTxFrames = senders * packetsPerSender;
        const long expectedRxBytes = expectedTxFrames * packetSize;

        using var frameSignal = new AutoResetEvent(false);
        session.AttachTap(new DelegateTap("test.signal", _ => frameSignal.Set()));

        var observedSequences = new List<long>(expectedTxFrames * 2 + 16);
        using var readerStopCts = new CancellationTokenSource();
        var readerTask = Task.Run(() =>
        {
            long lastSeq = 0;
            var batch = new List<DataFrame>(128);
            while (!readerStopCts.IsCancellationRequested)
            {
                batch.Clear();
                var copied = store.CopySince(lastSeq, batch, maxCount: 128);
                for (var i = 0; i < copied; i++)
                {
                    observedSequences.Add(batch[i].SequenceId);
                    lastSeq = batch[i].SequenceId;
                }

                if (copied == 0)
                {
                    frameSignal.WaitOne(1);
                }
            }

            // Final drain after writers complete.
            while (true)
            {
                batch.Clear();
                var copied = store.CopySince(lastSeq, batch, maxCount: 256);
                if (copied == 0)
                {
                    break;
                }

                for (var i = 0; i < copied; i++)
                {
                    observedSequences.Add(batch[i].SequenceId);
                    lastSeq = batch[i].SequenceId;
                }
            }
        });

        var senderTasks = Enumerable.Range(0, senders).Select(async senderId =>
        {
            for (var n = 0; n < packetsPerSender; n++)
            {
                await session.SendRawAsync(new byte[] { (byte)senderId, (byte)(n & 0xFF) });
                if ((n & 0xF) == 0)
                {
                    await Task.Yield();
                }
            }
        }).ToArray();

        await Task.WhenAll(senderTasks);

        // Wait until all TX frames are stored and 100% of echoed bytes are accounted for
        // (either received as RX frames or explicitly reported via DropOldest data_loss markers).
        await WaitUntilAsync(
            () =>
            {
                var current = store.SnapshotAll();
                var txCount = 0;
                long rxBytes = 0;
                long droppedBytes = 0;
                for (var i = 0; i < current.Count; i++)
                {
                    var frame = current[i];
                    if (frame.Direction == FrameDirection.Tx)
                    {
                        txCount++;
                    }
                    else if (frame.Direction == FrameDirection.Rx)
                    {
                        rxBytes += frame.Payload.Length;
                    }
                    else if (TryParseDataLossMarker(frame, out var lost))
                    {
                        droppedBytes += lost;
                    }
                }

                return txCount == expectedTxFrames && rxBytes + droppedBytes == expectedRxBytes;
            },
            timeoutMs: 5_000);

        readerStopCts.Cancel();
        frameSignal.Set();
        await readerTask;

        var snapshot = store.SnapshotAll();
        var totalTx = snapshot.Count(static f => f.Direction == FrameDirection.Tx);
        var totalRx = snapshot.Count(static f => f.Direction == FrameDirection.Rx);
        var totalRxBytes = snapshot.Where(static f => f.Direction == FrameDirection.Rx).Sum(static f => (long)f.Payload.Length);
        var totalDroppedBytes = snapshot.Sum(static f => TryParseDataLossMarker(f, out var lost) ? lost : 0L);

        Assert.Equal(expectedTxFrames, totalTx);
        Assert.True(totalRx > 0, "Expected concurrent RX frames alongside TX frames.");
        Assert.Equal(expectedRxBytes, totalRxBytes + totalDroppedBytes);
        for (var i = 1; i < snapshot.Count; i++)
        {
            Assert.Equal(snapshot[i - 1].SequenceId + 1, snapshot[i].SequenceId);
        }

        Assert.Equal(snapshot.Select(static f => f.SequenceId).ToArray(), observedSequences.ToArray());
    }

    [Fact]
    public async Task ReentrantTap_SynchronousSendRawAsync_PreservesStoreAndTapSequenceOrder()
    {
        var transport = new LoopbackSerialTransport { EchoWrites = true };
        var discovery = new FakeDiscoveryService();
        var store = new RawFrameStore();
        await using var session = new PortSession(
            new SingleTransportFactory(transport),
            discovery,
            new ChecksumRegistry(),
            store);

        session.UpdateFraming(new FramingOptions(FramingMode.Immediate), ReceiveViewMode.Hex);

        var repliedOnce = 0;
        var downstreamObserved = new List<(long SequenceId, FrameDirection Direction)>();

        // First tap mimics an O(1) AutoReplyTap triggering a synchronous write inside OnFrame.
        session.AttachTap(new DelegateTap("test.reentrant-reply", frame =>
        {
            if (frame.Direction == FrameDirection.Rx && Interlocked.Exchange(ref repliedOnce, 1) == 0)
            {
                _ = session.SendRawAsync(new byte[] { 0xAA, 0xBB });
            }
        }));

        // Downstream tap mimics FileRecorderTap verifying strict monotonic SequenceId delivery.
        session.AttachTap(new DelegateTap("test.downstream-recorder", frame =>
        {
            downstreamObserved.Add((frame.SequenceId, frame.Direction));
        }));

        await session.ConnectAsync(CreatePort("COM5", "usb:10C4:EA60:sn:REENT1"), new SerialConfig());
        transport.InjectRx(new byte[] { 0x01, 0x02 });

        // Expected sequence: 1:Marker(connected) -> 2:Rx(01 02) -> 3:Tx(AA BB) -> 4:Rx(AA BB echoed).
        await WaitUntilAsync(() => store.SnapshotAll().Count >= 4 && downstreamObserved.Count >= 4);

        var snapshot = store.SnapshotAll();
        Assert.Equal(4, snapshot.Count);
        Assert.Equal(
            [(1L, FrameDirection.Marker), (2L, FrameDirection.Rx), (3L, FrameDirection.Tx), (4L, FrameDirection.Rx)],
            snapshot.Select(static f => (f.SequenceId, f.Direction)).ToArray());

        // Downstream tap must also observe the exact same strict SequenceId order.
        Assert.Equal(
            snapshot.Select(static f => (f.SequenceId, f.Direction)).ToArray(),
            downstreamObserved.ToArray());

        // Incremental CopySince binary search must visit every single frame without skipping.
        var copySinceObserved = new List<long>();
        var batch = new List<DataFrame>();
        long cursor = 0;
        while (true)
        {
            batch.Clear();
            var copied = store.CopySince(cursor, batch, maxCount: 1);
            if (copied == 0)
            {
                break;
            }

            copySinceObserved.Add(batch[0].SequenceId);
            cursor = batch[0].SequenceId;
        }

        Assert.Equal([1L, 2L, 3L, 4L], copySinceObserved.ToArray());
    }

    [Fact]
    public async Task DisconnectAsync_WhenBeforePipelineReadHookWaitsOnlyOnPipelineToken_DoesNotHang()
    {
        var transport = new LoopbackSerialTransport { EchoWrites = false };
        var discovery = new FakeDiscoveryService();
        var hookEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var session = new PortSession(
            new SingleTransportFactory(transport),
            discovery,
            new ChecksumRegistry(),
            new RawFrameStore(),
            beforePipelineReadHook: async ct =>
            {
                hookEntered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            });

        await session.ConnectAsync(CreatePort("COM5", "usb:10C4:EA60:sn:HOOKCT"), new SerialConfig());
        await hookEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // DisconnectAsync must cancel pipelineCts before awaiting pipelineTask so hooks waiting only on ct exit cleanly.
        await session.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(SessionState.Disconnected, session.State);
    }

    [Fact]
    public async Task WriteDeviceRemoved_TransitionsToReconnectingAndAutoReconnects()
    {
        var transports = new Queue<LoopbackSerialTransport>(
        [
            new LoopbackSerialTransport { EchoWrites = false },
            new LoopbackSerialTransport { EchoWrites = false },
        ]);
        var firstTransport = transports.Peek();
        var discovery = new FakeDiscoveryService();
        await using var session = new PortSession(
            new QueueTransportFactory(transports),
            discovery,
            new ChecksumRegistry(),
            new RawFrameStore(),
            reconnectSettleDelay: TimeSpan.FromMilliseconds(10),
            reconnectBackoffDelays: [TimeSpan.FromMilliseconds(10)]);

        var reconnectingTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reconnectedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sawReconnecting = false;

        session.StateChanged += (_, e) =>
        {
            if (e.NewState == SessionState.Reconnecting)
            {
                sawReconnecting = true;
                reconnectingTcs.TrySetResult();
            }
            else if (sawReconnecting && e.NewState == SessionState.Connected)
            {
                reconnectedTcs.TrySetResult();
            }
        };

        var originalPort = CreatePort("COM5", "usb:10C4:EA60:sn:WRREM1");
        await session.ConnectAsync(originalPort, new SerialConfig());

        // Trigger DeviceRemoved on the write path while ReadAsync is idle and waiting.
        firstTransport.FailNextWriteWithDeviceRemoved = true;
        var writeEx = await Assert.ThrowsAsync<SerialTransportException>(() =>
            session.SendRawAsync(new byte[] { 0x55 }));
        Assert.Equal(SerialErrorKind.DeviceRemoved, writeEx.Kind);

        // Session must NOT stay stranded in Connected; it must transition to Reconnecting.
        await reconnectingTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(SessionState.Reconnecting, session.State);

        var repluggedPort = CreatePort("COM11", "usb:10C4:EA60:sn:WRREM1");
        discovery.RaisePortsChanged([repluggedPort], added: [repluggedPort], removed: [originalPort]);

        await reconnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(SessionState.Connected, session.State);
        Assert.Equal("COM11", session.CurrentPort?.PortName);
    }

    [Fact]
    public async Task SlowConnectAsync_IsCanceledImmediatelyByDisconnectAndDispose()
    {
        var discovery = new FakeDiscoveryService();

        // Case 1: DisconnectAsync aborts an in-flight slow OpenAsync immediately.
        {
            var slowTransport = new LoopbackSerialTransport
            {
                EchoWrites = false,
                SimulatedOpenDelay = TimeSpan.FromSeconds(10),
            };
            await using var session = CreateSession(slowTransport, discovery);

            var connectingTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.StateChanged += (_, e) =>
            {
                if (e.NewState == SessionState.Connecting)
                {
                    connectingTcs.TrySetResult();
                }
            };

            var connectTask = session.ConnectAsync(CreatePort("COM8", "usb:10C4:EA60:sn:SLOW1"), new SerialConfig());
            await connectingTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));

            await session.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(2));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connectTask.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(SessionState.Disconnected, session.State);
        }

        // Case 2: DisposeAsync aborts an in-flight slow OpenAsync immediately and leaves State == Disconnected.
        {
            var slowTransport = new LoopbackSerialTransport
            {
                EchoWrites = false,
                SimulatedOpenDelay = TimeSpan.FromSeconds(10),
            };
            var session = CreateSession(slowTransport, discovery);

            var connectingTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.StateChanged += (_, e) =>
            {
                if (e.NewState == SessionState.Connecting)
                {
                    connectingTcs.TrySetResult();
                }
            };

            var connectTask = session.ConnectAsync(CreatePort("COM8", "usb:10C4:EA60:sn:SLOW2"), new SerialConfig());
            await connectingTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));

            await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connectTask.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(SessionState.Disconnected, session.State);
        }
    }

    [Fact]
    public async Task SendRacingWithDisconnectAndDispose_NeverLeaksRawObjectDisposedException()
    {
        for (var i = 0; i < 20; i++)
        {
            var transport = new LoopbackSerialTransport
            {
                EchoWrites = false,
                SimulatedWriteDelay = TimeSpan.FromMilliseconds(2),
            };
            var discovery = new FakeDiscoveryService();
            var session = CreateSession(transport, discovery);

            await session.ConnectAsync(CreatePort("COM5", $"usb:10C4:EA60:sn:WR{i}"), new SerialConfig());

            var sendTasks = Enumerable.Range(0, 6).Select(async _ =>
            {
                try
                {
                    await session.SendRawAsync(new byte[] { 0x01, 0x02, 0x03 });
                }
                catch (SerialTransportException)
                {
                    // Expected classified error when port closes mid-write.
                }
                catch (OperationCanceledException)
                {
                    // Expected if canceled during teardown.
                }
            }).ToArray();

            var teardownTask = (i % 2 == 0)
                ? session.DisconnectAsync()
                : session.DisposeAsync().AsTask();

            await Task.WhenAll([.. sendTasks, teardownTask]).WaitAsync(TimeSpan.FromSeconds(5));
            await session.DisposeAsync();
        }
    }

    [Fact]
    public async Task UpdateFramingRacingWithDisconnect_DoesNotLeakFramingWakeCts()
    {
        var discovery = new FakeDiscoveryService();
        await using var session = new PortSession(
            new FuncTransportFactory(static () => new LoopbackSerialTransport { EchoWrites = false }),
            discovery,
            new ChecksumRegistry(),
            new RawFrameStore());

        for (var i = 0; i < 15; i++)
        {
            await session.ConnectAsync(CreatePort("COM5", "usb:10C4:EA60:sn:WAKE1"), new SerialConfig());

            var framingTask = Task.Run(() =>
            {
                for (var j = 0; j < 20; j++)
                {
                    session.UpdateFraming(
                        new FramingOptions(FramingMode.Auto),
                        (j % 2 == 0) ? ReceiveViewMode.Text : ReceiveViewMode.Hex);
                }
            });

            var disconnectTask = Task.Run(() => session.DisconnectAsync());
            await Task.WhenAll(framingTask, disconnectTask).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(session.HasActiveFramingWakeCts);
        }
    }

    [Fact]
    public async Task ReconnectPortClaimer_ReturningFalse_AbortsWithoutConnectingOrOpeningTransport()
    {
        var discovery = new FakeDiscoveryService();
        var transport1 = new LoopbackSerialTransport();
        var factoryCreateCount = 0;
        var factory = new FuncTransportFactory(() =>
        {
            var count = Interlocked.Increment(ref factoryCreateCount);
            return count == 1 ? transport1 : throw new InvalidOperationException("Transport should not be created after claimer rejection.");
        });

        await using var session = new PortSession(
            factory,
            discovery,
            new ChecksumRegistry(),
            new RawFrameStore(),
            reconnectSettleDelay: TimeSpan.FromMilliseconds(10),
            reconnectBackoffDelays: [TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)]);

        var portCom5 = CreatePort("COM5", "usb:10C4:EA60:sn:CLAIM1");
        var portCom9 = CreatePort("COM9", "usb:10C4:EA60:sn:CLAIM1");

        var observedStatesAfterUnplug = new List<SessionState>();
        var errors = new List<SessionErrorEventArgs>();
        var claimCalls = 0;
        var trackStates = false;

        session.StateChanged += (_, e) =>
        {
            if (trackStates)
            {
                lock (observedStatesAfterUnplug)
                {
                    observedStatesAfterUnplug.Add(e.NewState);
                }
            }
        };
        session.ErrorOccurred += (_, e) =>
        {
            lock (errors)
            {
                errors.Add(e);
            }
        };

        await session.ConnectAsync(portCom5, new SerialConfig(115200));
        session.ReconnectPortClaimer = matched =>
        {
            Interlocked.Increment(ref claimCalls);
            Assert.Equal("COM9", matched.PortName);
            return false;
        };

        transport1.SimulateDeviceRemoved();
        await WaitUntilAsync(() => session.State == SessionState.Reconnecting);

        trackStates = true;
        discovery.RaisePortsChanged([portCom9], [portCom9], []);

        await WaitUntilAsync(() => session.State == SessionState.Disconnected);
        await Task.Delay(80); // Confirm no delayed retry fires after coordinator stop.

        Assert.Equal(1, Volatile.Read(ref claimCalls));
        Assert.Equal(1, Volatile.Read(ref factoryCreateCount));
        lock (observedStatesAfterUnplug)
        {
            Assert.DoesNotContain(SessionState.Connecting, observedStatesAfterUnplug);
            Assert.Equal([SessionState.Disconnected], observedStatesAfterUnplug);
        }

        lock (errors)
        {
            // Claimer already owns conflict UX (e.g., "In use in Tab X [Switch to Tab]");
            // PortSession must NOT overwrite it with a generic PortBusy ErrorOccurred event.
            Assert.DoesNotContain(errors, e => e.Kind == SerialErrorKind.PortBusy);
        }

        var markers = session.Frames.SnapshotAll()
            .Where(static f => f.Direction == FrameDirection.Marker)
            .Select(static f => Encoding.UTF8.GetString(f.Payload.Span))
            .ToArray();
        Assert.Contains("marker:disconnected", markers);
    }

    [Fact]
    public async Task ReconnectPortClaimer_ThrowingException_AbortsToDisconnectedWithoutWedging()
    {
        var discovery = new FakeDiscoveryService();
        var transport1 = new LoopbackSerialTransport();
        var factoryCreateCount = 0;
        var factory = new FuncTransportFactory(() =>
        {
            var count = Interlocked.Increment(ref factoryCreateCount);
            return count == 1 ? transport1 : throw new InvalidOperationException("Transport should not open after claimer throw.");
        });

        await using var session = new PortSession(
            factory,
            discovery,
            new ChecksumRegistry(),
            new RawFrameStore(),
            reconnectSettleDelay: TimeSpan.FromMilliseconds(10),
            reconnectBackoffDelays: [TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)]);

        var portCom5 = CreatePort("COM5", "usb:10C4:EA60:sn:CLAIMERR");
        var portCom9 = CreatePort("COM9", "usb:10C4:EA60:sn:CLAIMERR");

        var observedStatesAfterUnplug = new List<SessionState>();
        var errors = new List<SessionErrorEventArgs>();
        var claimCalls = 0;
        var trackStates = false;

        session.StateChanged += (_, e) =>
        {
            if (trackStates)
            {
                lock (observedStatesAfterUnplug)
                {
                    observedStatesAfterUnplug.Add(e.NewState);
                }
            }
        };
        session.ErrorOccurred += (_, e) =>
        {
            lock (errors)
            {
                errors.Add(e);
            }
        };

        await session.ConnectAsync(portCom5, new SerialConfig(115200));
        session.ReconnectPortClaimer = _ =>
        {
            Interlocked.Increment(ref claimCalls);
            throw new InvalidOperationException("Simulated claimer bug.");
        };

        transport1.SimulateDeviceRemoved();
        await WaitUntilAsync(() => session.State == SessionState.Reconnecting);

        trackStates = true;
        discovery.RaisePortsChanged([portCom9], [portCom9], []);

        await WaitUntilAsync(() => session.State == SessionState.Disconnected);
        await Task.Delay(80);

        Assert.Equal(1, Volatile.Read(ref claimCalls));
        Assert.Equal(1, Volatile.Read(ref factoryCreateCount));
        lock (observedStatesAfterUnplug)
        {
            Assert.DoesNotContain(SessionState.Connecting, observedStatesAfterUnplug);
            Assert.Equal([SessionState.Disconnected], observedStatesAfterUnplug);
        }

        lock (errors)
        {
            Assert.Contains(errors, e => e.Kind == SerialErrorKind.Unknown && e.Detail is not null && e.Detail.Contains("Simulated claimer bug.", StringComparison.Ordinal));
        }

        var markers = session.Frames.SnapshotAll()
            .Where(static f => f.Direction == FrameDirection.Marker)
            .Select(static f => Encoding.UTF8.GetString(f.Payload.Span))
            .ToArray();
        Assert.Contains("marker:disconnected", markers);
    }

    [Fact]
    public async Task ReconnectPortClaimer_InvokedBeforeEachBackoffAttempt()
    {
        var discovery = new FakeDiscoveryService();
        var transport1 = new LoopbackSerialTransport();
        var transport2 = new LoopbackSerialTransport();
        var createAttempt = 0;

        var factory = new FuncTransportFactory(() =>
        {
            var attempt = Interlocked.Increment(ref createAttempt);
            return attempt switch
            {
                1 => transport1,
                2 => new FailingOpenTransport(SerialErrorKind.PortBusy),
                _ => transport2,
            };
        });

        await using var session = new PortSession(
            factory,
            discovery,
            new ChecksumRegistry(),
            new RawFrameStore(),
            reconnectSettleDelay: TimeSpan.FromMilliseconds(10),
            reconnectBackoffDelays: [TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)]);

        var portCom5 = CreatePort("COM5", "usb:10C4:EA60:sn:CLAIM2");
        var portCom9 = CreatePort("COM9", "usb:10C4:EA60:sn:CLAIM2");

        var claimCalls = 0;
        session.ReconnectPortClaimer = _ =>
        {
            Interlocked.Increment(ref claimCalls);
            return true;
        };

        await session.ConnectAsync(portCom5, new SerialConfig(115200));
        transport1.SimulateDeviceRemoved();
        await WaitUntilAsync(() => session.State == SessionState.Reconnecting);

        discovery.RaisePortsChanged([portCom9], [portCom9], []);
        await WaitUntilAsync(() => session.State == SessionState.Connected);

        // Attempt 1 failed open -> Attempt 2 succeeded; claimer must have run once per attempt.
        Assert.Equal(2, Volatile.Read(ref claimCalls));
        Assert.Equal("COM9", session.CurrentPort?.PortName);
    }

    [Fact]
    public async Task InternalConstructor_AcceptsCustomIRawFrameStoreAndDefaultChannelId()
    {
        var discovery = new FakeDiscoveryService();
        var transport = new LoopbackSerialTransport();
        var customStore = new DiscardFrameStore();

        await using var session = new PortSession(
            new SingleTransportFactory(transport),
            discovery,
            new ChecksumRegistry(),
            customStore);

        var port = CreatePort("COM11", "usb:10C4:EA60:sn:DISCARD");
        await session.ConnectAsync(port, new SerialConfig(115200));
        transport.InjectRx("PING\n"u8.ToArray());

        await WaitUntilAsync(() => customStore.AppendedFrames.Any(static f => f.Direction == FrameDirection.Rx));

        Assert.Same(customStore, session.Frames);
        Assert.All(customStore.AppendedFrames, static f => Assert.Equal(BusChannelIds.Default, f.ChannelId));
    }

    private sealed class FailingOpenTransport(SerialErrorKind errorKind) : ISerialTransport
    {
        public bool IsOpen => false;

        public string? PortName => null;

        public PinSignals CurrentPins => default;

        public event EventHandler<PinSignals>? PinChanged
        {
            add { }
            remove { }
        }

        public Task OpenAsync(string portName, SerialConfig config, CancellationToken ct = default) =>
            throw new SerialTransportException(errorKind, $"Simulated {errorKind} on {portName}");

        public Task CloseAsync(CancellationToken ct = default) => Task.CompletedTask;

        public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => ValueTask.FromResult(0);

        public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default) => ValueTask.CompletedTask;

        public void SetDtr(bool enabled)
        {
        }

        public void SetRts(bool enabled)
        {
        }

        public Task SendBreakAsync(int durationMs = 250, CancellationToken ct = default) => Task.CompletedTask;

        public void FlushBuffers()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DiscardFrameStore : IRawFrameStore
    {
        private readonly Lock _lock = new();
        private readonly List<DataFrame> _seen = [];

        public IReadOnlyList<DataFrame> AppendedFrames
        {
            get
            {
                lock (_lock)
                {
                    return [.. _seen];
                }
            }
        }

        public int Count => 0;

        public long TotalBytes => 0;

        public long EvictedFrameCount => 0;

        public long LatestSequenceId => 0;

        public long ClearedThroughSequenceId => 0;

        public long OldestSequenceId => 0;

        public int MaxFrames => 0;

        public long MaxTotalBytes => 0;

        public void Append(in DataFrame frame)
        {
            lock (_lock)
            {
                _seen.Add(frame);
            }
        }

        public int CopySince(long afterSequenceId, List<DataFrame> destination, int maxCount = 2000) => 0;

        public int CopyLatest(List<DataFrame> destination, int maxCount)
        {
            ArgumentNullException.ThrowIfNull(destination);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCount);
            return 0;
        }

        public IReadOnlyList<DataFrame> SnapshotAll() => [];

        public void SetCapacity(int maxFrames, long? maxTotalBytes = null)
        {
        }

        public void Clear()
        {
        }
    }

    private static PortSession CreateSession(LoopbackSerialTransport transport, IPortDiscoveryService discovery) =>
        new(
            new SingleTransportFactory(transport),
            discovery,
            new ChecksumRegistry(),
            new RawFrameStore(),
            reconnectSettleDelay: TimeSpan.FromMilliseconds(10),
            reconnectBackoffDelays: [TimeSpan.FromMilliseconds(10)]);

    private static PortDescriptor CreatePort(string portName, string fingerprint) =>
        new(
            portName,
            $"Test Adapter ({portName})",
            "Test Adapter",
            "Test Adapter",
            "Test Vendor",
            "TestDriver",
            null,
            true,
            new DeviceIdentity(fingerprint, DeviceIdentityConfidence.SerialNumber, "10C4", "EA60", "SN", null, null));

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 3000)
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

    private sealed class SingleTransportFactory(ISerialTransport transport) : ISerialTransportFactory
    {
        public ISerialTransport Create() => transport;
    }

    private sealed class FuncTransportFactory(Func<ISerialTransport> create) : ISerialTransportFactory
    {
        public ISerialTransport Create() => create();
    }

    private sealed class QueueTransportFactory(Queue<LoopbackSerialTransport> queue) : ISerialTransportFactory
    {
        public ISerialTransport Create() => queue.Dequeue();
    }

    private sealed class FakeDiscoveryService : IPortDiscoveryService
    {
        private IReadOnlyList<PortDescriptor> _ports = [];

        public event EventHandler<PortsChangedEventArgs>? PortsChanged;

        public IReadOnlyList<PortDescriptor> GetPorts() => _ports;

        public void StartWatching()
        {
        }

        public void StopWatching()
        {
        }

        public void RaisePortsChanged(
            IReadOnlyList<PortDescriptor> current,
            IReadOnlyList<PortDescriptor> added,
            IReadOnlyList<PortDescriptor> removed)
        {
            _ports = current;
            PortsChanged?.Invoke(this, new PortsChangedEventArgs
            {
                CurrentPorts = current,
                Added = added,
                Removed = removed,
            });
        }

        public void Dispose()
        {
        }
    }

    private sealed class RecordingTap(string id) : ISessionTap
    {
        private readonly Lock _lock = new();
        private readonly List<DataFrame> _rxFrames = [];

        public string Id { get; } = id;

        public bool IsEnabled { get; set; } = true;

        public IReadOnlyList<DataFrame> RxFrames
        {
            get
            {
                lock (_lock)
                {
                    return [.. _rxFrames];
                }
            }
        }

        public void OnFrame(in DataFrame frame)
        {
            if (frame.Direction != FrameDirection.Rx)
            {
                return;
            }

            lock (_lock)
            {
                _rxFrames.Add(frame);
            }
        }
    }

    private sealed class ThrowingTap(string id) : ISessionTap
    {
        public string Id { get; } = id;

        public bool IsEnabled { get; set; } = true;

        public void OnFrame(in DataFrame frame) =>
            throw new InvalidOperationException("Simulated tap failure.");
    }

    private sealed class DelegateTap(string id, Action<DataFrame> onFrame) : ISessionTap
    {
        public string Id { get; } = id;

        public bool IsEnabled { get; set; } = true;

        public void OnFrame(in DataFrame frame) => onFrame(frame);
    }

    private static bool TryParseDataLossMarker(in DataFrame frame, out long droppedBytes)
    {
        droppedBytes = 0;
        if (frame.Direction != FrameDirection.Marker)
        {
            return false;
        }

        const string prefix = "marker:data_loss:";
        var text = Encoding.UTF8.GetString(frame.Payload.Span);
        return text.StartsWith(prefix, StringComparison.Ordinal)
            && long.TryParse(text.AsSpan(prefix.Length), out droppedBytes);
    }
}
