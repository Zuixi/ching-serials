using ChingSerials.Core.Transport;
using Xunit;

namespace ChingSerials.Core.Tests.Transport;

public sealed class SerialPortStreamTransportRaceTests
{
    [Fact]
    public async Task WriteAsync_WhenStreamThrowsObjectDisposedException_MapsToPortNotFoundAndReleasesLock()
    {
        var fakeHandle = new RaceFakeStreamHandle { ThrowOdeOnWrite = true };
        await using var transport = new SerialPortStreamTransport((_, _) => fakeHandle);

        await transport.OpenAsync("COM9", new SerialConfig());

        var ex = await Assert.ThrowsAsync<SerialTransportException>(async () =>
            await transport.WriteAsync(new byte[] { 0x01, 0x02 }));

        Assert.Equal(SerialErrorKind.PortNotFound, ex.Kind);
        Assert.IsType<ObjectDisposedException>(ex.InnerException);

        // Verify _writeLock was released and subsequent write succeeds once the race condition clears.
        fakeHandle.ThrowOdeOnWrite = false;
        await transport.WriteAsync(new byte[] { 0x03 });
        Assert.Equal(1, fakeHandle.SuccessfulWrites);
    }

    [Fact]
    public async Task SendBreakAsync_WhenBreakStateSetterThrowsObjectDisposedException_MapsToPortNotFoundAndReleasesLock()
    {
        var fakeHandle = new RaceFakeStreamHandle { ThrowOdeOnBreakEnable = true };
        await using var transport = new SerialPortStreamTransport((_, _) => fakeHandle);

        await transport.OpenAsync("COM9", new SerialConfig());

        var ex = await Assert.ThrowsAsync<SerialTransportException>(() =>
            transport.SendBreakAsync(durationMs: 10));

        Assert.Equal(SerialErrorKind.PortNotFound, ex.Kind);
        Assert.IsType<ObjectDisposedException>(ex.InnerException);

        // Verify _writeLock was released cleanly.
        fakeHandle.ThrowOdeOnBreakEnable = false;
        await transport.SendBreakAsync(durationMs: 10);
        Assert.Equal(1, fakeHandle.BreakEnableCount);
    }

    [Fact]
    public async Task SendBreakAsync_WhenBreakDisableThrowsObjectDisposedException_ExitsCleanly()
    {
        var fakeHandle = new RaceFakeStreamHandle { ThrowOdeOnBreakDisable = true };
        await using var transport = new SerialPortStreamTransport((_, _) => fakeHandle);

        await transport.OpenAsync("COM9", new SerialConfig());
        await transport.SendBreakAsync(durationMs: 10);

        Assert.Equal(1, fakeHandle.BreakEnableCount);
    }

    private sealed class RaceFakeStreamHandle : SerialPortStreamTransport.ISerialPortStreamHandle
    {
        private bool _isOpen;
        private bool _breakState;

        public bool ThrowOdeOnWrite { get; set; }

        public bool ThrowOdeOnBreakEnable { get; set; }

        public bool ThrowOdeOnBreakDisable { get; set; }

        public int SuccessfulWrites { get; private set; }

        public int BreakEnableCount { get; private set; }

        public bool IsOpen => _isOpen;

        public bool DtrEnable { get; set; }

        public bool RtsEnable { get; set; }

        public bool CtsHolding => false;

        public bool DsrHolding => false;

        public bool CDHolding => false;

        public bool RingHolding => false;

        public bool BreakState
        {
            get => _breakState;
            set
            {
                ObjectDisposedException.ThrowIf(value && ThrowOdeOnBreakEnable, "SerialPortStream");
                ObjectDisposedException.ThrowIf(!value && ThrowOdeOnBreakDisable, "SerialPortStream");

                if (value)
                {
                    BreakEnableCount++;
                }

                _breakState = value;
            }
        }

        public event EventHandler? PinChanged
        {
            add { }
            remove { }
        }

        public void Open() => _isOpen = true;

        public void Close() => _isOpen = false;

        public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct) =>
            ValueTask.FromCanceled<int>(ct);

        public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            ObjectDisposedException.ThrowIf(ThrowOdeOnWrite, "SerialPortStream");

            SuccessfulWrites++;
            return ValueTask.CompletedTask;
        }

        public void DiscardInBuffer()
        {
        }

        public void DiscardOutBuffer()
        {
        }

        public void Dispose() => _isOpen = false;
    }
}
