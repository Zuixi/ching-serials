using ChingSerials.Core.Transport;
using Xunit;

namespace ChingSerials.Core.Tests.Transport;

public sealed class LoopbackSerialTransportTests
{
    [Fact]
    public async Task EchoRoundTrip_PreservesAll256ByteValues()
    {
        await using var transport = new LoopbackSerialTransport();
        await transport.OpenAsync("COM12", new SerialConfig(BaudRate: 921600));

        var payload = new byte[256];
        for (var i = 0; i < 256; i++)
        {
            payload[i] = (byte)i;
        }

        await transport.WriteAsync(payload);

        var received = new byte[256];
        var total = 0;
        while (total < 256)
        {
            var n = await transport.ReadAsync(received.AsMemory(total));
            total += n;
        }

        Assert.Equal(payload, received);
    }

    [Fact]
    public async Task ConcurrentWrites_AreSerializedAndNeverInterleave()
    {
        await using var transport = new LoopbackSerialTransport
        {
            EchoWrites = false,
            SimulatedWriteDelay = TimeSpan.FromMilliseconds(5),
        };
        await transport.OpenAsync("COM5", new SerialConfig());

        var packetA = Enumerable.Repeat((byte)0xAA, 64).ToArray();
        var packetB = Enumerable.Repeat((byte)0xBB, 64).ToArray();

        await Task.WhenAll(
            transport.WriteAsync(packetA).AsTask(),
            transport.WriteAsync(packetB).AsTask());

        var written = transport.GetWrittenChunksSnapshot();
        Assert.Equal(2, written.Count);
        Assert.All(written, chunk =>
        {
            Assert.Equal(64, chunk.Length);
            Assert.True(chunk.All(b => b == chunk[0]), "Bytes from concurrent writes must not interleave.");
        });
    }

    [Fact]
    public async Task SimulateDeviceRemoved_InterruptsPendingReadWithDeviceRemoved()
    {
        await using var transport = new LoopbackSerialTransport { EchoWrites = false };
        await transport.OpenAsync("COM5", new SerialConfig());

        var buffer = new byte[64];
        var readTask = transport.ReadAsync(buffer).AsTask();

        transport.SimulateDeviceRemoved();

        var ex = await Assert.ThrowsAsync<SerialTransportException>(() => readTask);
        Assert.Equal(SerialErrorKind.DeviceRemoved, ex.Kind);
        Assert.False(transport.IsOpen);
    }

    [Fact]
    public async Task ExplicitDtrAndRts_DefaultFalseAndFirePinChangedOnToggle()
    {
        await using var transport = new LoopbackSerialTransport();
        var events = new List<PinSignals>();
        transport.PinChanged += (_, pins) => events.Add(pins);

        await transport.OpenAsync("COM3", new SerialConfig());

        Assert.False(transport.CurrentPins.Dtr);
        Assert.False(transport.CurrentPins.Rts);

        transport.SetDtr(true);
        transport.SetRts(true);

        Assert.True(transport.CurrentPins.Dtr);
        Assert.True(transport.CurrentPins.Rts);
        Assert.True(transport.CurrentPins.Dsr);
        Assert.True(transport.CurrentPins.Cts);
        Assert.True(events.Count >= 3);
    }

    [Fact]
    public async Task SetRts_WhenRtsCtsFlowControlActive_IsSafeNoOp()
    {
        await using var transport = new LoopbackSerialTransport();
        await transport.OpenAsync("COM3", new SerialConfig(FlowControl: SerialFlowControl.RtsCts, InitialRts: true));

        Assert.False(transport.CurrentPins.Rts);
        transport.SetRts(true);
        Assert.False(transport.CurrentPins.Rts);
    }

    [Fact]
    public async Task OpenAsync_InvalidConfig_ThrowsInvalidConfig()
    {
        await using var transport = new LoopbackSerialTransport();

        var ex1 = await Assert.ThrowsAsync<SerialTransportException>(() =>
            transport.OpenAsync("", new SerialConfig()));
        Assert.Equal(SerialErrorKind.InvalidConfig, ex1.Kind);

        var ex2 = await Assert.ThrowsAsync<SerialTransportException>(() =>
            transport.OpenAsync("COM3", new SerialConfig(BaudRate: 0)));
        Assert.Equal(SerialErrorKind.InvalidConfig, ex2.Kind);

        var ex3 = await Assert.ThrowsAsync<SerialTransportException>(() =>
            transport.OpenAsync("COM3", new SerialConfig(DataBits: 9)));
        Assert.Equal(SerialErrorKind.InvalidConfig, ex3.Kind);
    }

    [Fact]
    public async Task OpenWithDeferredCleanupAsync_CancellationDefersDisposeUntilInFlightOpenCompletes()
    {
        using var openStarted = new ManualResetEventSlim(false);
        using var allowOpenToFinish = new ManualResetEventSlim(false);
        using var disposeCompleted = new ManualResetEventSlim(false);
        var disposeCount = 0;
        var resource = new object();

        using var cts = new CancellationTokenSource();

        var openTask = SerialPortStreamTransport.OpenWithDeferredCleanupAsync(
            resource,
            openAction: _ =>
            {
                openStarted.Set();
                allowOpenToFinish.Wait();
            },
            disposeAction: _ =>
            {
                Interlocked.Increment(ref disposeCount);
                disposeCompleted.Set();
            },
            cts.Token);

        Assert.True(openStarted.Wait(TimeSpan.FromSeconds(2)));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => openTask.WaitAsync(TimeSpan.FromSeconds(2)));

        // Must NOT have disposed while openAction is still running on the background thread.
        Assert.Equal(0, Volatile.Read(ref disposeCount));

        allowOpenToFinish.Set();
        Assert.True(disposeCompleted.Wait(TimeSpan.FromSeconds(2)));
        Assert.Equal(1, Volatile.Read(ref disposeCount));
    }

    [Fact]
    public async Task OpenWithDeferredCleanupAsync_AbandonedFaultingOpenStillDisposesCleanly()
    {
        using var openStarted = new ManualResetEventSlim(false);
        using var allowOpenToFail = new ManualResetEventSlim(false);
        using var disposeCompleted = new ManualResetEventSlim(false);
        var disposeCount = 0;

        using var cts = new CancellationTokenSource();

        var openTask = SerialPortStreamTransport.OpenWithDeferredCleanupAsync(
            new object(),
            openAction: _ =>
            {
                openStarted.Set();
                allowOpenToFail.Wait();
                throw new IOException("Simulated delayed open failure.");
            },
            disposeAction: _ =>
            {
                Interlocked.Increment(ref disposeCount);
                disposeCompleted.Set();
            },
            cts.Token);

        Assert.True(openStarted.Wait(TimeSpan.FromSeconds(2)));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => openTask.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(0, Volatile.Read(ref disposeCount));

        allowOpenToFail.Set();
        Assert.True(disposeCompleted.Wait(TimeSpan.FromSeconds(2)));
        Assert.Equal(1, Volatile.Read(ref disposeCount));
    }

    [Fact]
    public async Task WriteAsync_RacingWithDisposeAsync_TranslatesToSerialTransportException()
    {
        var transport = new LoopbackSerialTransport
        {
            EchoWrites = false,
            SimulatedWriteDelay = TimeSpan.FromMilliseconds(5),
        };
        await transport.OpenAsync("COM5", new SerialConfig());

        var writeTask = transport.WriteAsync(new byte[] { 0x01, 0x02 }).AsTask();
        await transport.DisposeAsync();

        try
        {
            await writeTask;
        }
        catch (SerialTransportException ex)
        {
            Assert.Equal(SerialErrorKind.PortNotFound, ex.Kind);
        }

        // Subsequent write after dispose must also return SerialTransportException, never raw ObjectDisposedException.
        var afterDispose = await Assert.ThrowsAsync<SerialTransportException>(() =>
            transport.WriteAsync(new byte[] { 0x03 }).AsTask());
        Assert.Equal(SerialErrorKind.PortNotFound, afterDispose.Kind);
    }
}
