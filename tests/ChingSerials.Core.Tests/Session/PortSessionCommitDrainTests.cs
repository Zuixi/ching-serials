using System.Text;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Session;
using ChingSerials.Core.Transport;
using Xunit;

namespace ChingSerials.Core.Tests.Session;

/// <summary>
/// Z4 / ADR-0010 commit-drain invariants: tap fan-out never runs while the session write lock is
/// held, TX wire order equals TX <see cref="DataFrame.SequenceId"/> order, and agent writes aborted
/// after reaching the driver leave an honest <c>marker:tx_aborted</c>.
/// </summary>
public sealed class PortSessionCommitDrainTests
{
    [Fact]
    public async Task BlockingTap_DoesNotDelayAConcurrentWriter()
    {
        var transport = new LoopbackSerialTransport { EchoWrites = false };
        await using var session = CreateSession(new SingleTransportFactory(transport));
        await session.ConnectAsync(CreatePort("COM5"), new SerialConfig());

        using var tap = new BlockingTap();
        session.AttachTap(tap);

        var first = Task.Run(() => session.SendRawWithResultAsync("FIRST"u8.ToArray(), FrameOrigin.User));
        Assert.True(await tap.Entered.WaitAsync(TimeSpan.FromSeconds(2)), "The blocking tap was never invoked.");

        // A concurrent writer must never be held hostage by a slow tap (Z4), even though the first
        // send's drain loop keeps this threadpool thread busy inside the tap.
        var second = await Task.Run(() => session.SendRawWithResultAsync("SECOND"u8.ToArray(), FrameOrigin.User))
            .WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(6, second.BytesSent);

        Assert.False(first.IsCompleted, "The first writer should still be blocked in the tap.");

        tap.Release();
        await first.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task TapThatSynchronouslySends_DoesNotDeadlock()
    {
        var transport = new LoopbackSerialTransport { EchoWrites = false };
        await using var session = CreateSession(new SingleTransportFactory(transport));
        await session.ConnectAsync(CreatePort("COM5"), new SerialConfig());

        var tap = new SynchronousSendTap(session, "NESTED"u8.ToArray());
        session.AttachTap(tap);

        await session.SendRawWithResultAsync("OUTER"u8.ToArray(), FrameOrigin.User)
            .WaitAsync(TimeSpan.FromSeconds(5));

        var tx = TxFrames(session);
        Assert.Equal(2, tx.Length);
        Assert.Equal("OUTER"u8.ToArray(), tx[0].Payload.ToArray());
        Assert.Equal("NESTED"u8.ToArray(), tx[1].Payload.ToArray());
        Assert.True(tap.DidSend);
    }

    [Fact]
    public async Task EightConcurrentWriters_KeepWireOrderEqualToTxSequenceOrder()
    {
        var transport = new LoopbackSerialTransport { EchoWrites = false };
        await using var session = CreateSession(new SingleTransportFactory(transport));
        await session.ConnectAsync(CreatePort("COM5"), new SerialConfig());

        var outcomes = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(i => Task.Run(
                () => session.SendRawWithResultAsync(Encoding.UTF8.GetBytes($"W{i}"), FrameOrigin.User))));

        var written = transport.GetWrittenChunksSnapshot()
            .Select(static chunk => Encoding.UTF8.GetString(chunk))
            .ToArray();
        var tx = TxFrames(session);
        var txPayloads = tx.Select(static frame => Encoding.UTF8.GetString(frame.Payload.Span)).ToArray();

        Assert.Equal(8, tx.Length);
        Assert.Equal(txPayloads, written);
        Assert.Equal(
            tx.Select(static f => f.SequenceId).ToArray(),
            outcomes.Select(static o => o.SequenceId).Order().ToArray());
    }

    [Fact]
    public async Task McpWriteAbortedAfterWriteIsInvoked_CommitsTxAbortedMarker()
    {
        var transport = new ThrowingWriteTransport();
        await using var session = CreateSession(new SingleTransportFactory(transport));
        await session.ConnectAsync(CreatePort("COM5"), new SerialConfig());
        session.ClearFrames(); // Drop the connect marker so only the aborted-write marker is asserted.

        await Assert.ThrowsAsync<SerialTransportException>(
            () => session.SendRawWithResultAsync("ABCDE"u8.ToArray(), FrameOrigin.Mcp));

        var marker = Assert.Single(Markers(session));
        Assert.Equal("marker:tx_aborted:5", Encoding.UTF8.GetString(marker.Payload.Span));
        Assert.Equal(FrameOrigin.Mcp, marker.Origin);

        session.ClearFrames();
        await Assert.ThrowsAsync<SerialTransportException>(
            () => session.SendRawWithResultAsync("ABCDE"u8.ToArray(), FrameOrigin.User));

        Assert.Empty(Markers(session));
    }

    [Fact]
    public async Task AppendMarker_CommitsMarkerWithRequestedOriginWithoutTouchingTransport()
    {
        var transport = new LoopbackSerialTransport { EchoWrites = false };
        await using var session = CreateSession(new SingleTransportFactory(transport));
        await session.ConnectAsync(CreatePort("COM5"), new SerialConfig());
        session.ClearFrames(); // Drop the connect marker so only the explicit agent-note marker is asserted.

        session.AppendMarker("marker:agent_note:hello", FrameOrigin.Mcp);

        var frame = Assert.Single(Markers(session));
        Assert.Equal("marker:agent_note:hello", Encoding.UTF8.GetString(frame.Payload.Span));
        Assert.Equal(FrameOrigin.Mcp, frame.Origin);
        Assert.Empty(transport.GetWrittenChunksSnapshot());
    }

    [Fact]
    public async Task EmptyPayload_ReturnsNoOpOutcomeWithoutCommittingAFrame()
    {
        var transport = new LoopbackSerialTransport { EchoWrites = false };
        await using var session = CreateSession(new SingleTransportFactory(transport));
        await session.ConnectAsync(CreatePort("COM5"), new SerialConfig());

        var outcome = await session.SendRawWithResultAsync(ReadOnlyMemory<byte>.Empty);

        Assert.Equal(new SendOutcome(0, 0), outcome);
        Assert.Empty(TxFrames(session));
    }

    private static DataFrame[] TxFrames(PortSession session) =>
        session.Frames.SnapshotAll().Where(static f => f.Direction == FrameDirection.Tx).ToArray();

    private static DataFrame[] Markers(PortSession session) =>
        session.Frames.SnapshotAll().Where(static f => f.Direction == FrameDirection.Marker).ToArray();

    private static PortSession CreateSession(ISerialTransportFactory factory) =>
        new(
            factory,
            new NoopDiscovery(),
            new ChecksumRegistry(),
            new RawFrameStore(),
            reconnectSettleDelay: TimeSpan.FromMilliseconds(10),
            reconnectBackoffDelays: [TimeSpan.FromMilliseconds(10)]);

    private static PortDescriptor CreatePort(string portName) =>
        new(
            portName,
            $"Test Adapter ({portName})",
            "Test Adapter",
            "Test Adapter",
            "Test Vendor",
            "TestDriver",
            null,
            true,
            new DeviceIdentity($"usb:10C4:EA60:sn:{portName}", DeviceIdentityConfidence.SerialNumber, "10C4", "EA60", "SN", null, null));

    private sealed class BlockingTap : ISessionTap, IDisposable
    {
        private readonly SemaphoreSlim _entered = new(0, 1);
        private readonly ManualResetEventSlim _release = new(false);

        public string Id => "test.blocking";

        public bool IsEnabled { get; set; } = true;

        public SemaphoreSlim Entered => _entered;

        public void Release() => _release.Set();

        public void OnFrame(in DataFrame frame)
        {
            _entered.Release();
            _release.Wait(TimeSpan.FromSeconds(10));
        }

        public void Dispose() => _release.Dispose();
    }

    private sealed class SynchronousSendTap(IPortSession session, byte[] nestedPayload) : ISessionTap
    {
        private int _sent;

        public string Id => "test.sync-send";

        public bool IsEnabled { get; set; } = true;

        public bool DidSend => Volatile.Read(ref _sent) != 0;

        public void OnFrame(in DataFrame frame)
        {
            if (frame.Direction != FrameDirection.Tx || Interlocked.Exchange(ref _sent, 1) != 0)
            {
                return;
            }

            session.SendRawWithResultAsync(nestedPayload).GetAwaiter().GetResult();
        }
    }

    private sealed class SingleTransportFactory(ISerialTransport transport) : ISerialTransportFactory
    {
        public ISerialTransport Create() => transport;
    }

    private sealed class ThrowingWriteTransport : ISerialTransport
    {
        public bool IsOpen { get; private set; }

        public string? PortName { get; private set; }

        public PinSignals CurrentPins => default;

        public event EventHandler<PinSignals>? PinChanged
        {
            add { }
            remove { }
        }

        public Task OpenAsync(string portName, SerialConfig config, CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(ct.IsCancellationRequested, this);
            IsOpen = true;
            PortName = portName;
            return Task.CompletedTask;
        }

        public Task CloseAsync(CancellationToken ct = default)
        {
            IsOpen = false;
            return Task.CompletedTask;
        }

        public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            ValueTask.FromResult(0);

        public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default) =>
            throw new SerialTransportException(SerialErrorKind.WriteFailed, "Simulated write failure.");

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

    private sealed class NoopDiscovery : IPortDiscoveryService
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
