using ChingSerials.Core.Discovery;
using ChingSerials.Core.Modbus;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Session;
using ChingSerials.Core.Storage;
using ChingSerials.Core.Transport;
using Xunit;

namespace ChingSerials.Core.Tests.Modbus;

public sealed class ModbusMasterEngineTests
{
    [Fact]
    public async Task ReadOnceAsync_SucceedsInRealPortSessionTextMode_EvenWhenPayloadContainsNewline0x0A()
    {
        var loopback = new LoopbackSerialTransport();
        var discovery = new StubDiscoveryService();
        var checksums = new ChecksumRegistry(ChecksumRegistry.CreateBuiltInProviders());
        await using var session = new PortSession(new SingleTransportFactory(loopback), discovery, checksums);
        await using var engine = new ModbusMasterEngine();
        session.AttachByteTap(engine);

        // Keep PortSession in default Text view (FramingMode.Auto -> '\n' delimiter)!
        session.UpdateFraming(new FramingOptions(FramingMode.Auto), ReceiveViewMode.Text);
        var identity = new DeviceIdentity("COM99", DeviceIdentityConfidence.PortNameOnly, null, null, null, null, null);
        var port = new PortDescriptor("COM99", "Loopback", "Loopback", null, null, null, null, false, identity);
        await session.ConnectAsync(port, new SerialConfig(BaudRate: 115200));

        // Inject a response whose register value is 0x000A ('\n') as soon as the TX frame arrives.
        var respWithNewline = new byte[] { 0x01, 0x03, 0x04, 0x00, 0x0A, 0x0A, 0x0A, 0x00, 0x00 };
        AppendCrc(respWithNewline);

        var readTask = engine.ReadOnceAsync(session, 1, ModbusFunctionCode.ReadHoldingRegisters, 0, 2, timeoutMs: 1000);
        await Task.Delay(20);
        loopback.InjectRx(respWithNewline);

        var result = await readTask;
        Assert.True(result.Succeeded);
        Assert.Equal([(ushort)0x000A, (ushort)0x0A0A], result.Registers);
    }

    [Fact]
    public async Task ReadOnceAsync_ReconcilesCountsAndIgnoresCorruptedNoiseUntilTimeoutOrValidReply()
    {
        var session = new FakePortSession();
        await using var engine = new ModbusMasterEngine();
        session.AttachByteTap(engine);

        // 1. Broadcast read rejected immediately as InvalidRequest.
        var broadcastRead = await engine.ReadOnceAsync(session, 0, ModbusFunctionCode.ReadHoldingRegisters, 0, 1, timeoutMs: 100);
        Assert.Equal(ModbusErrorKind.InvalidRequest, broadcastRead.ErrorKind);

        // 2. Address overflow rejected immediately as InvalidRequest.
        var overflowRead = await engine.ReadOnceAsync(session, 1, ModbusFunctionCode.ReadHoldingRegisters, 0xFFF0, 100, timeoutMs: 100);
        Assert.Equal(ModbusErrorKind.InvalidRequest, overflowRead.ErrorKind);

        // 3. Response register count mismatch (requested 2, got 1) -> InvalidResponse with Expected/Actual.
        session.OnSendRaw = _ =>
        {
            var wrongCount = new byte[] { 0x01, 0x03, 0x02, 0x00, 0x01, 0x00, 0x00 };
            AppendCrc(wrongCount);
            session.EmitRxBytes(wrongCount);
        };
        var mismatch = await engine.ReadOnceAsync(session, 1, ModbusFunctionCode.ReadHoldingRegisters, 0, 2, timeoutMs: 200);
        Assert.False(mismatch.Succeeded);
        Assert.Equal(ModbusErrorKind.InvalidResponse, mismatch.ErrorKind);
        Assert.Equal(2, mismatch.ExpectedCount);
        Assert.Equal(1, mismatch.ActualCount);

        // 4. Corrupted CRC noise followed by timeout -> honest Timeout (NOT false CrcError).
        session.OnSendRaw = _ => session.EmitRxBytes([0x01, 0x03, 0x02, 0x00, 0x01, 0xFF, 0xFF]);
        var timeoutResult = await engine.ReadOnceAsync(session, 1, ModbusFunctionCode.ReadHoldingRegisters, 0, 1, timeoutMs: 80);
        Assert.False(timeoutResult.Succeeded);
        Assert.Equal(ModbusErrorKind.Timeout, timeoutResult.ErrorKind);

        // 5. Exception response -> Exception.
        session.OnSendRaw = _ => session.EmitRxBytes([0x01, 0x83, 0x02, 0xC0, 0xF1]);
        var exResult = await engine.ReadOnceAsync(session, 1, ModbusFunctionCode.ReadHoldingRegisters, 0, 1, timeoutMs: 200);
        Assert.Equal(ModbusErrorKind.Exception, exResult.ErrorKind);
        Assert.Equal(ModbusExceptionCode.IllegalDataAddress, exResult.ExceptionCode);

        // TransactionIds must be strictly increasing.
        Assert.True(exResult.TransactionId > timeoutResult.TransactionId);
        Assert.True(timeoutResult.TransactionId > mismatch.TransactionId);
    }

    [Fact]
    public async Task WriteSingleRegisterAsync_BroadcastSlaveZero_SucceedsWithoutWaitingForReply()
    {
        var session = new FakePortSession();
        await using var engine = new ModbusMasterEngine();
        session.AttachByteTap(engine);

        var result = await engine.WriteSingleRegisterAsync(session, slaveId: 0, address: 10, value: 42, timeoutMs: 100);

        Assert.True(result.Succeeded);
        Assert.Null(result.ResponseFrame);
    }

    [Fact]
    public async Task StartPolling_RapidRestartsAndDisconnect_NeverThrowObjectDisposedException()
    {
        var session = new FakePortSession();
        await using var engine = new ModbusMasterEngine();
        session.AttachByteTap(engine);

        session.OnSendRaw = _ =>
        {
            var resp = new byte[] { 0x01, 0x03, 0x02, 0x00, 0x07, 0x00, 0x00 };
            AppendCrc(resp);
            session.EmitRxBytes(resp);
        };

        // Stress rapid StartPolling restarts (previously disposed old CTS while old loop still ran).
        for (var i = 0; i < 8; i++)
        {
            engine.StartPolling(session, 1, ModbusFunctionCode.ReadHoldingRegisters, (ushort)i, 1, intervalMs: 50, timeoutMs: 200);
            await Task.Delay(10);
        }

        Assert.True(engine.Status.IsPolling);

        var stoppedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.StatusChanged += (_, s) =>
        {
            if (!s.IsPolling)
            {
                stoppedTcs.TrySetResult();
            }
        };

        session.SetState(SessionState.Disconnected);
        await stoppedTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(engine.Status.IsPolling);
    }

    [Fact]
    public void DecoderTap_ReferenceCountedConsumersAndBackfillDeduplication()
    {
        var req = ModbusRtuCodec.BuildReadRequest(1, ModbusFunctionCode.ReadHoldingRegisters, 0, 2);

        using var tap = new ModbusDecoderTap();
        Assert.False(tap.IsEnabled);

        // Ignored while no consumer is active (zero overhead).
        tap.OnBytes(new RawByteChunk(DateTimeOffset.UtcNow, FrameDirection.Tx, req, 115200));
        Assert.Empty(tap.GetFrames());

        using (tap.AcquireConsumer())
        {
            Assert.True(tap.IsEnabled);
            var frame = new DataFrame(42, DateTimeOffset.UtcNow, FrameDirection.Tx, req);
            tap.Backfill([frame]);
            tap.Backfill([frame]);
            Assert.Single(tap.GetFrames());
        }

        Assert.False(tap.IsEnabled);
    }

    [Fact]
    public async Task ReadOnceAsync_IgnoresStaleLateReplyWithEarlierTimestamp()
    {
        var session = new FakePortSession();
        await using var engine = new ModbusMasterEngine();
        session.AttachByteTap(engine);

        var staleReply = new byte[] { 0x01, 0x03, 0x02, 0x99, 0x99, 0x00, 0x00 };
        AppendCrc(staleReply);
        var freshReply = new byte[] { 0x01, 0x03, 0x02, 0x00, 0x42, 0x00, 0x00 };
        AppendCrc(freshReply);

        session.OnSendRaw = _ =>
        {
            // Deliver a stale response timestamped 200 ms BEFORE the request was sent, followed by the real reply.
            session.EmitRxBytes(staleReply, DateTimeOffset.UtcNow.AddMilliseconds(-200));
            session.EmitRxBytes(freshReply, DateTimeOffset.UtcNow.AddMilliseconds(5));
        };

        var result = await engine.ReadOnceAsync(session, 1, ModbusFunctionCode.ReadHoldingRegisters, 0x0100, 1, timeoutMs: 250);
        Assert.True(result.Succeeded);
        Assert.Equal([(ushort)0x0042], result.Registers);
    }

    [Fact]
    public async Task ReadOnceAsync_FlushesStalePartialRxBytesVisiblyWithoutCorruptingNextRead()
    {
        var session = new FakePortSession();
        await using var engine = new ModbusMasterEngine();
        session.AttachByteTap(engine);

        // Hold an active decoder observer and feed truncated/noisy partial bytes from an earlier exchange.
        using var observer = engine.AcquireConsumer();
        session.EmitRxBytes([0x01, 0x03, 0x02, 0xAB], DateTimeOffset.UtcNow.AddMilliseconds(-50));

        var validReply = new byte[] { 0x01, 0x03, 0x02, 0x00, 0x77, 0x00, 0x00 };
        AppendCrc(validReply);
        session.OnSendRaw = _ => session.EmitRxBytes(validReply, DateTimeOffset.UtcNow.AddMilliseconds(1));

        var result = await engine.ReadOnceAsync(session, 1, ModbusFunctionCode.ReadHoldingRegisters, 0, 1, timeoutMs: 250);

        Assert.True(result.Succeeded);
        Assert.Equal([(ushort)0x0077], result.Registers);
        // The truncated fragment was flushed visibly into decoder history as InvalidCrc (R4).
        Assert.Contains(engine.GetFrames(), f => f.Kind == ModbusFrameKind.InvalidCrc);
    }

    [Fact]
    public async Task DisposeAsync_WhileTransactionInFlight_ReturnsCancelledNotTimeout()
    {
        var session = new FakePortSession();
        var engine = new ModbusMasterEngine();
        session.AttachByteTap(engine);

        var inFlight = engine.ReadOnceAsync(session, 1, ModbusFunctionCode.ReadHoldingRegisters, 0, 1, timeoutMs: 5000);
        await Task.Delay(25);
        await engine.DisposeAsync();

        var result = await inFlight;
        Assert.False(result.Succeeded);
        Assert.Equal(ModbusErrorKind.Cancelled, result.ErrorKind);
    }

    [Fact]
    public async Task Engine_RejectsInvalidSlaveIdAbove247OnReadsAndWrites()
    {
        var session = new FakePortSession();
        await using var engine = new ModbusMasterEngine();
        session.AttachByteTap(engine);

        var singleCoil = new[] { true };
        var singleReg = new ushort[] { 1 };
        var r = await engine.ReadOnceAsync(session, 248, ModbusFunctionCode.ReadHoldingRegisters, 0, 1);
        var w05 = await engine.WriteSingleCoilAsync(session, 248, 0, true);
        var w06 = await engine.WriteSingleRegisterAsync(session, 248, 0, 1);
        var w0F = await engine.WriteMultipleCoilsAsync(session, 248, 0, singleCoil);
        var w10 = await engine.WriteMultipleRegistersAsync(session, 248, 0, singleReg);

        Assert.Equal(ModbusErrorKind.InvalidRequest, r.ErrorKind);
        Assert.Equal(ModbusErrorKind.InvalidRequest, w05.ErrorKind);
        Assert.Equal(ModbusErrorKind.InvalidRequest, w06.ErrorKind);
        Assert.Equal(ModbusErrorKind.InvalidRequest, w0F.ErrorKind);
        Assert.Equal(ModbusErrorKind.InvalidRequest, w10.ErrorKind);
    }

    [Fact]
    public void DecoderTap_BackfillAfterLiveFrames_DeduplicatesAndPreservesOrder()
    {
        var req1 = ModbusRtuCodec.BuildReadRequest(1, ModbusFunctionCode.ReadHoldingRegisters, 0, 1);
        var req2 = ModbusRtuCodec.BuildReadRequest(2, ModbusFunctionCode.ReadHoldingRegisters, 0, 1);
        var tOld = DateTimeOffset.UtcNow.AddSeconds(-5);
        var tLive = DateTimeOffset.UtcNow;

        using var tap = new ModbusDecoderTap();
        using var lease = tap.AcquireConsumer();

        // Live frame arrives first.
        tap.OnBytes(new RawByteChunk(tLive, FrameDirection.Tx, req2, 115200));
        // Backfill contains both the older historical frame and the already-captured live frame.
        tap.Backfill([
            new DataFrame(1, tOld, FrameDirection.Tx, req1),
            new DataFrame(2, tLive, FrameDirection.Tx, req2),
        ]);

        var frames = tap.GetFrames();
        Assert.Equal(2, frames.Count);
        Assert.Equal((byte)1, frames[0].SlaveId);
        Assert.Equal((byte)2, frames[1].SlaveId);
    }

    [Fact]
    public async Task ModbusConfigStore_PersistsAndSanitizesAcrossReload()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "ching-modbus-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new StoragePaths(tempDir, tempDir, packageFamilyName: null);
            var jsonStore = new AtomicJsonStore();
            using var store1 = new ModbusConfigStore(paths, jsonStore);

            var custom = new ModbusMasterConfig(
                SlaveId: 250,
                ReadFunctionCode: ModbusFunctionCode.ReadInputRegisters,
                StartAddress: 0xFFFC,
                Quantity: 100, // clamped to 4 so 0xFFFC + 4 == 0x10000
                PollIntervalMs: 10,
                TimeoutMs: 750,
                DataFormat: ModbusDataFormat.Float32,
                ByteOrder: ModbusByteOrder.Cdab,
                HexAddressDisplay: true,
                WriteFunctionCode: ModbusFunctionCode.WriteMultipleRegisters,
                WriteAddress: 0x0200,
                WriteValueText: "1.5, 2.5");

            await store1.SaveAsync(custom);

            using var store2 = new ModbusConfigStore(paths, jsonStore);
            await store2.LoadAsync();

            Assert.Equal((byte)247, store2.Current.SlaveId);
            Assert.Equal((ushort)4, store2.Current.Quantity);
            Assert.Equal(ModbusMasterEngine.MinPollIntervalMs, store2.Current.PollIntervalMs);
            Assert.Equal(ModbusDataFormat.Float32, store2.Current.DataFormat);
            Assert.Equal(ModbusByteOrder.Cdab, store2.Current.ByteOrder);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static void AppendCrc(byte[] frame)
    {
        var crc = new Crc16ModbusChecksum().Compute(frame.AsSpan(0, frame.Length - 2));
        frame[^2] = crc.Span[0];
        frame[^1] = crc.Span[1];
    }

    private sealed class SingleTransportFactory(ISerialTransport transport) : ISerialTransportFactory
    {
        public ISerialTransport Create() => transport;
    }

    private sealed class StubDiscoveryService : IPortDiscoveryService
    {
        public event EventHandler<PortsChangedEventArgs>? PortsChanged
        {
            add { }
            remove { }
        }

        public IReadOnlyList<PortDescriptor> GetPorts() => [];

        public void StartWatching() { }

        public void StopWatching() { }

        public void Dispose() { }
    }

    private sealed class FakePortSession : IPortSession
    {
        private readonly List<ISessionByteTap> _byteTaps = [];
        private long _seq;
        private SessionState _state = SessionState.Connected;

        public Action<ReadOnlyMemory<byte>>? OnSendRaw { get; set; }

        public SessionState State => _state;

        public PortDescriptor? CurrentPort => null;

        public SerialConfig CurrentConfig => new(BaudRate: 115200);

        public PinSignals CurrentPins => default;

        public IRawFrameStore Frames { get; } = new RawFrameStore();

        public FramingOptions FramingOptions => new();

        public TrafficSnapshot Traffic => default;

        public bool AutoReconnectEnabled { get; set; }

        public Func<PortDescriptor, bool>? ReconnectPortClaimer { get; set; }

        public event EventHandler<SessionStateChangedEventArgs>? StateChanged;

        public event EventHandler<SessionErrorEventArgs>? ErrorOccurred
        {
            add { }
            remove { }
        }

        public event EventHandler<PinSignals>? PinChanged
        {
            add { }
            remove { }
        }

        public void SetState(SessionState next)
        {
            var prev = _state;
            _state = next;
            StateChanged?.Invoke(this, new SessionStateChangedEventArgs(prev, next, null));
        }

        public void EmitRxBytes(byte[] bytes, DateTimeOffset? timestamp = null)
        {
            var chunk = new RawByteChunk(timestamp ?? DateTimeOffset.UtcNow, FrameDirection.Rx, bytes, CurrentConfig.BaudRate);
            foreach (var tap in _byteTaps)
            {
                if (tap.IsEnabled)
                {
                    tap.OnBytes(in chunk);
                }
            }
        }

        public Task ConnectAsync(PortDescriptor port, SerialConfig config, CancellationToken ct = default) => Task.CompletedTask;

        public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task<SendOutcome> SendWithResultAsync(SendRequest request, CancellationToken ct = default) =>
            Task.FromResult(new SendOutcome(0, 0));

        public Task<SendOutcome> SendRawWithResultAsync(
            ReadOnlyMemory<byte> payload,
            FrameOrigin origin = FrameOrigin.User,
            CancellationToken ct = default)
        {
            var seq = Interlocked.Increment(ref _seq);
            var chunk = new RawByteChunk(DateTimeOffset.UtcNow, FrameDirection.Tx, payload.ToArray(), CurrentConfig.BaudRate);
            foreach (var tap in _byteTaps)
            {
                if (tap.IsEnabled)
                {
                    tap.OnBytes(in chunk);
                }
            }

            OnSendRaw?.Invoke(payload);
            return Task.FromResult(new SendOutcome(seq, payload.Length));
        }

        public void AppendMarker(string markerText, FrameOrigin origin = FrameOrigin.Unknown) { }

        public Task SendAsync(SendRequest request, CancellationToken ct = default) => Task.CompletedTask;

        public Task SendRawAsync(ReadOnlyMemory<byte> payload, CancellationToken ct = default) =>
            SendRawWithResultAsync(payload, FrameOrigin.User, ct);

        public void SetDtr(bool enabled) { }

        public void SetRts(bool enabled) { }

        public Task SendBreakAsync(int durationMs = 250, CancellationToken ct = default) => Task.CompletedTask;

        public void UpdateFraming(FramingOptions options, ReceiveViewMode activeViewMode) { }

        public void ClearFrames() { }

        public void ResetCounters() { }

        public void AttachTap(ISessionTap tap) { }

        public void DetachTap(string tapId) { }

        public void AttachByteTap(ISessionByteTap tap) => _byteTaps.Add(tap);

        public void DetachByteTap(string tapId) => _byteTaps.RemoveAll(t => t.Id == tapId);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
