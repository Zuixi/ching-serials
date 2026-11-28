using System.Threading.Channels;

namespace ChingSerials.Core.Transport;

public sealed class LoopbackSerialTransport : ISerialTransport
{
    private readonly Lock _stateLock = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly List<byte[]> _writtenChunks = [];

    private Channel<byte[]>? _rxChannel;
    private CancellationTokenSource? _closeCts;
    private byte[]? _pendingRemainder;
    private int _pendingOffset;
    private SerialConfig _activeConfig = new();
    private PinSignals _currentPins;
    private string? _portName;
    private bool _isOpen;
    private volatile bool _deviceRemoved;
    private volatile bool _disposed;

    public bool EchoWrites { get; set; } = true;

    public bool LoopbackPins { get; set; } = true;

    public TimeSpan SimulatedWriteDelay { get; set; } = TimeSpan.Zero;

    public TimeSpan SimulatedOpenDelay { get; set; } = TimeSpan.Zero;

    public SerialErrorKind? NextOpenFailure { get; set; }

    public bool FailNextWriteWithDeviceRemoved { get; set; }

    public int OpenCallCount { get; private set; }

    public int BreakCount { get; private set; }

    public bool IsOpen
    {
        get
        {
            lock (_stateLock)
            {
                return _isOpen && !_disposed;
            }
        }
    }

    public string? PortName
    {
        get
        {
            lock (_stateLock)
            {
                return _portName;
            }
        }
    }

    public PinSignals CurrentPins
    {
        get
        {
            lock (_stateLock)
            {
                return _currentPins;
            }
        }
    }

    public SerialConfig ActiveConfig
    {
        get
        {
            lock (_stateLock)
            {
                return _activeConfig;
            }
        }
    }

    public event EventHandler<PinSignals>? PinChanged;

    public IReadOnlyList<byte[]> GetWrittenChunksSnapshot()
    {
        lock (_stateLock)
        {
            return _writtenChunks.Select(static chunk => chunk.ToArray()).ToArray();
        }
    }

    public async Task OpenAsync(string portName, SerialConfig config, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(config);
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(portName))
        {
            throw new SerialTransportException(SerialErrorKind.InvalidConfig, "Port name must not be empty.");
        }

        if (config.BaudRate <= 0 || config.DataBits is < 5 or > 8)
        {
            throw new SerialTransportException(SerialErrorKind.InvalidConfig, "Invalid serial configuration.");
        }

        OpenCallCount++;

        if (SimulatedOpenDelay > TimeSpan.Zero)
        {
            await Task.Delay(SimulatedOpenDelay, ct);
        }

        var failure = NextOpenFailure;
        if (failure is not null)
        {
            NextOpenFailure = null;
            throw new SerialTransportException(failure.Value, $"Simulated open failure: {failure.Value}.");
        }

        PinSignals initialPins;
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _closeCts?.Dispose();
            _closeCts = new CancellationTokenSource();
            _rxChannel = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
            });
            _pendingRemainder = null;
            _pendingOffset = 0;
            _activeConfig = config;
            _portName = portName.Trim().ToUpperInvariant();
            _deviceRemoved = false;
            _isOpen = true;

            var rts = config.FlowControl is not (SerialFlowControl.RtsCts or SerialFlowControl.RtsCtsXonXoff) && config.InitialRts;
            initialPins = BuildPins(config.InitialDtr, rts);
            _currentPins = initialPins;
        }

        PinChanged?.Invoke(this, initialPins);
    }

    public Task CloseAsync(CancellationToken ct = default)
    {
        CancellationTokenSource? cts;
        Channel<byte[]>? channel;

        lock (_stateLock)
        {
            if (!_isOpen && _closeCts is null)
            {
                return Task.CompletedTask;
            }

            _isOpen = false;
            _portName = null;
            _pendingRemainder = null;
            _pendingOffset = 0;
            cts = _closeCts;
            _closeCts = null;
            channel = _rxChannel;
            _rxChannel = null;
        }

        channel?.Writer.TryComplete();
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Ignore concurrent disposal.
            }

            cts.Dispose();
        }

        return Task.CompletedTask;
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        Channel<byte[]>? channel;
        CancellationTokenSource linkedCts;

        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_deviceRemoved)
            {
                throw new SerialTransportException(SerialErrorKind.DeviceRemoved, "Simulated device removal.");
            }

            if (!_isOpen || _rxChannel is null || _closeCts is null)
            {
                throw new SerialTransportException(SerialErrorKind.PortNotFound, "Loopback transport is not open.");
            }

            if (_pendingRemainder is not null)
            {
                return DrainPendingLocked(buffer.Span);
            }

            channel = _rxChannel;
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _closeCts.Token);
        }

        using (linkedCts)
        {
            try
            {
                var chunk = await channel.Reader.ReadAsync(linkedCts.Token);
                lock (_stateLock)
                {
                    if (_deviceRemoved)
                    {
                        throw new SerialTransportException(SerialErrorKind.DeviceRemoved, "Simulated device removal.");
                    }

                    if (chunk.Length <= buffer.Length)
                    {
                        chunk.AsSpan().CopyTo(buffer.Span);
                        return chunk.Length;
                    }

                    chunk.AsSpan(0, buffer.Length).CopyTo(buffer.Span);
                    _pendingRemainder = chunk;
                    _pendingOffset = buffer.Length;
                    return buffer.Length;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex) when (_deviceRemoved)
            {
                throw new SerialTransportException(SerialErrorKind.DeviceRemoved, "Simulated device removal.", ex);
            }
            catch (ChannelClosedException ex)
            {
                if (_deviceRemoved)
                {
                    throw new SerialTransportException(SerialErrorKind.DeviceRemoved, "Simulated device removal.", ex);
                }

                throw new OperationCanceledException("Loopback transport closed.", ex, ct);
            }
        }
    }

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        if (data.IsEmpty)
        {
            return;
        }

        CancellationTokenSource linkedCts;
        lock (_stateLock)
        {
            if (_deviceRemoved)
            {
                throw new SerialTransportException(SerialErrorKind.DeviceRemoved, "Simulated device removal.");
            }

            if (_disposed || !_isOpen || _rxChannel is null || _closeCts is null)
            {
                throw new SerialTransportException(SerialErrorKind.PortNotFound, "Loopback transport is not open.");
            }

            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _closeCts.Token);
        }

        using (linkedCts)
        {
            try
            {
                await _writeLock.WaitAsync(linkedCts.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                throw new SerialTransportException(SerialErrorKind.PortNotFound, "Loopback transport was closed.", ex);
            }

            try
            {
                Channel<byte[]>? channel;
                bool echo;
                lock (_stateLock)
                {
                    if (_deviceRemoved)
                    {
                        throw new SerialTransportException(SerialErrorKind.DeviceRemoved, "Simulated device removal.");
                    }

                    if (_disposed || !_isOpen || _rxChannel is null)
                    {
                        throw new SerialTransportException(SerialErrorKind.PortNotFound, "Loopback transport is not open.");
                    }

                    channel = _rxChannel;
                    echo = EchoWrites;
                }

                if (FailNextWriteWithDeviceRemoved)
                {
                    FailNextWriteWithDeviceRemoved = false;
                    _deviceRemoved = true;
                    await CloseAsync(CancellationToken.None);
                    throw new SerialTransportException(SerialErrorKind.DeviceRemoved, "Simulated device removal during write.");
                }

                if (SimulatedWriteDelay > TimeSpan.Zero)
                {
                    await Task.Delay(SimulatedWriteDelay, linkedCts.Token);
                }

                var copy = data.ToArray();
                lock (_stateLock)
                {
                    if (_disposed || !_isOpen)
                    {
                        throw new SerialTransportException(SerialErrorKind.PortNotFound, "Loopback transport was closed during write.");
                    }

                    _writtenChunks.Add(copy);
                }

                if (echo)
                {
                    channel.Writer.TryWrite(copy.ToArray());
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                throw new SerialTransportException(SerialErrorKind.PortNotFound, "Loopback transport was closed during write.", ex);
            }
            finally
            {
                _writeLock.Release();
            }
        }
    }

    public void InjectRx(ReadOnlyMemory<byte> data)
    {
        if (data.IsEmpty)
        {
            return;
        }

        lock (_stateLock)
        {
            if (!_isOpen || _rxChannel is null)
            {
                throw new InvalidOperationException("Cannot inject RX data when transport is closed.");
            }

            _rxChannel.Writer.TryWrite(data.ToArray());
        }
    }

    public async Task InjectRxFloodAsync(int totalBytes, int chunkSize = 256, CancellationToken ct = default)
    {
        if (totalBytes <= 0)
        {
            return;
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkSize);

        var remaining = totalBytes;
        byte pattern = 0;

        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();
            var size = Math.Min(remaining, chunkSize);
            var chunk = new byte[size];
            for (var i = 0; i < size; i++)
            {
                chunk[i] = pattern++;
            }

            InjectRx(chunk);
            remaining -= size;
            if ((remaining & 0x3FFF) == 0)
            {
                await Task.Yield();
            }
        }
    }

    public void SimulateDeviceRemoved()
    {
        Channel<byte[]>? channel;
        lock (_stateLock)
        {
            _deviceRemoved = true;
            _isOpen = false;
            channel = _rxChannel;
            _rxChannel = null;
        }

        channel?.Writer.TryComplete();
    }

    public void SetDtr(bool enabled)
    {
        PinSignals updated;
        lock (_stateLock)
        {
            if (!_isOpen)
            {
                return;
            }

            updated = BuildPins(enabled, _currentPins.Rts);
            _currentPins = updated;
        }

        PinChanged?.Invoke(this, updated);
    }

    public void SetRts(bool enabled)
    {
        PinSignals updated;
        lock (_stateLock)
        {
            if (!_isOpen || _activeConfig.FlowControl is SerialFlowControl.RtsCts or SerialFlowControl.RtsCtsXonXoff)
            {
                return;
            }

            updated = BuildPins(_currentPins.Dtr, enabled);
            _currentPins = updated;
        }

        PinChanged?.Invoke(this, updated);
    }

    public async Task SendBreakAsync(int durationMs = 250, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(durationMs);

        CancellationTokenSource linkedCts;
        lock (_stateLock)
        {
            if (_deviceRemoved)
            {
                throw new SerialTransportException(SerialErrorKind.DeviceRemoved, "Simulated device removal.");
            }

            if (_disposed || !_isOpen || _closeCts is null)
            {
                throw new SerialTransportException(SerialErrorKind.PortNotFound, "Loopback transport is not open.");
            }

            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _closeCts.Token);
        }

        using (linkedCts)
        {
            try
            {
                await _writeLock.WaitAsync(linkedCts.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                throw new SerialTransportException(SerialErrorKind.PortNotFound, "Loopback transport was closed.", ex);
            }

            try
            {
                lock (_stateLock)
                {
                    if (_deviceRemoved)
                    {
                        throw new SerialTransportException(SerialErrorKind.DeviceRemoved, "Simulated device removal.");
                    }

                    if (_disposed || !_isOpen)
                    {
                        throw new SerialTransportException(SerialErrorKind.PortNotFound, "Loopback transport is not open.");
                    }
                }

                BreakCount++;
                await Task.Delay(Math.Min(durationMs, 10), linkedCts.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                throw new SerialTransportException(SerialErrorKind.PortNotFound, "Loopback transport was closed during break.", ex);
            }
            finally
            {
                _writeLock.Release();
            }
        }
    }

    public void FlushBuffers()
    {
        lock (_stateLock)
        {
            _pendingRemainder = null;
            _pendingOffset = 0;
            if (_rxChannel is not null)
            {
                while (_rxChannel.Reader.TryRead(out _))
                {
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        await CloseAsync();
        // Do not dispose _writeLock: SemaphoreSlim allocates no unmanaged WaitHandle unless
        // AvailableWaitHandle is accessed, and disposing it while async waiters cancel can
        // orphan the head waiter or leak raw ObjectDisposedException to racing senders.
    }

    private int DrainPendingLocked(Span<byte> destination)
    {
        var remainder = _pendingRemainder!;
        var available = remainder.Length - _pendingOffset;
        var toCopy = Math.Min(available, destination.Length);
        remainder.AsSpan(_pendingOffset, toCopy).CopyTo(destination);
        _pendingOffset += toCopy;

        if (_pendingOffset >= remainder.Length)
        {
            _pendingRemainder = null;
            _pendingOffset = 0;
        }

        return toCopy;
    }

    private PinSignals BuildPins(bool dtr, bool rts) =>
        LoopbackPins
            ? new PinSignals(Dtr: dtr, Rts: rts, Cts: rts, Dsr: dtr, Cd: false, Ri: false)
            : new PinSignals(Dtr: dtr, Rts: rts, Cts: false, Dsr: false, Cd: false, Ri: false);
}
