using System.Threading.Channels;
using ChingSerials.Core;
using ChingSerials.Core.Transport;

namespace ChingSerials.Cli.Tests.Host.Fakes;

/// <summary>
/// Deterministic <see cref="ISerialTransport"/> double. RX is injected through a channel, write/set
/// failures are scripted, and every open config and written byte is recorded for assertions.
/// </summary>
internal sealed class FakeSerialTransport : ISerialTransport
{
    private readonly Lock _lock = new();
    private readonly List<byte[]> _written = [];
    private readonly Queue<byte[]> _pendingReads = new();

    private Channel<byte[]> _rx = Channel.CreateUnbounded<byte[]>();
    private SerialErrorKind? _pendingReadError;
    private bool _closing;

    public string? PortName { get; private set; }

    public bool IsOpen { get; private set; }

    public PinSignals CurrentPins { get; private set; }

    public SerialConfig? LastOpenConfig { get; private set; }

    public int OpenCallCount { get; private set; }

    public int CloseCallCount { get; private set; }

    public int WriteCallCount { get; private set; }

    public int DisposeCallCount { get; private set; }

    public int DtrSetCount { get; private set; }

    public int RtsSetCount { get; private set; }

    public bool EchoWrites { get; set; }

    public TimeSpan OpenDelay { get; set; }

    public TimeProvider? DelayProvider { get; set; }

    public TimeSpan WriteDelay { get; set; }

    public Task? WriteGate { get; set; }

    public SerialErrorKind? OpenError { get; set; }

    public SerialErrorKind? NextWriteError { get; set; }

    public SerialErrorKind? NextReadError { get; set; }

    public Exception? CloseException { get; set; }

    public bool ThrowOnDispose { get; set; }

    public event EventHandler<PinSignals>? PinChanged;

    public byte[] WrittenBytes
    {
        get
        {
            lock (_lock)
            {
                return [.. _written.SelectMany(static chunk => chunk)];
            }
        }
    }

    public IReadOnlyList<byte[]> WrittenChunks
    {
        get
        {
            lock (_lock)
            {
                return [.. _written];
            }
        }
    }

    public async Task OpenAsync(string portName, SerialConfig config, CancellationToken ct = default)
    {
        OpenCallCount++;
        if (OpenDelay > TimeSpan.Zero)
        {
            await Task.Delay(OpenDelay, DelayProvider ?? TimeProvider.System, ct).ConfigureAwait(false);
        }

        if (OpenError is { } error)
        {
            OpenError = null;
            throw new SerialTransportException(error, $"open failed: {error}");
        }

        lock (_lock)
        {
            PortName = portName;
            LastOpenConfig = config;
            IsOpen = true;
            _closing = false;
            _pendingReads.Clear();
            _pendingReadError = null;
            _rx = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
            });
        }

        SetPins(new PinSignals(config.InitialDtr, config.InitialRts, false, false, false, false), raiseChanged: true);
    }

    public Task CloseAsync(CancellationToken ct = default)
    {
        CloseCallCount++;
        if (CloseException is { } closeException)
        {
            return Task.FromException(closeException);
        }

        lock (_lock)
        {
            IsOpen = false;
            _closing = true;
            _rx.Writer.TryComplete();
        }

        return Task.CompletedTask;
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (NextReadError is { } readError)
        {
            NextReadError = null;
            throw new SerialTransportException(readError, $"read failed: {readError}");
        }

        lock (_lock)
        {
            if (_pendingReads.Count > 0)
            {
                return DequeueLocked(buffer);
            }
        }

        byte[] chunk;
        try
        {
            chunk = await _rx.Reader.ReadAsync(ct).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            ct.ThrowIfCancellationRequested();
            if (_pendingReadError is { } pendingError)
            {
                _pendingReadError = null;
                throw new SerialTransportException(pendingError, $"read failed: {pendingError}");
            }

            if (_closing)
            {
                throw new OperationCanceledException(ct);
            }

            throw new SerialTransportException(SerialErrorKind.DeviceRemoved, "device removed");
        }

        lock (_lock)
        {
            _pendingReads.Enqueue(chunk);
            return DequeueLocked(buffer);
        }
    }

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        WriteCallCount++;
        if (WriteGate is { } gate)
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
        }

        if (WriteDelay > TimeSpan.Zero)
        {
            await Task.Delay(WriteDelay, DelayProvider ?? TimeProvider.System, ct).ConfigureAwait(false);
        }

        if (NextWriteError is { } writeError)
        {
            NextWriteError = null;
            if (writeError == SerialErrorKind.DeviceRemoved)
            {
                SimulateDeviceRemoved();
            }

            throw new SerialTransportException(writeError, $"write failed: {writeError}");
        }

        if (!IsOpen)
        {
            throw new SerialTransportException(SerialErrorKind.PortNotFound, "port is not open");
        }

        var owned = data.ToArray();
        lock (_lock)
        {
            _written.Add(owned);
        }

        if (EchoWrites)
        {
            InjectRx(owned);
        }
    }

    public void SetDtr(bool enabled)
    {
        DtrSetCount++;
        SetPins(CurrentPins with { Dtr = enabled }, raiseChanged: true);
    }

    public void SetRts(bool enabled)
    {
        RtsSetCount++;
        SetPins(CurrentPins with { Rts = enabled }, raiseChanged: true);
    }

    public Task SendBreakAsync(int durationMs = 250, CancellationToken ct = default) =>
        NextWriteError is { } error
            ? throw new SerialTransportException(error, $"break failed: {error}")
            : Task.CompletedTask;

    public void FlushBuffers()
    {
    }

    public void InjectRx(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty)
        {
            return;
        }

        _rx.Writer.TryWrite(payload.ToArray());
    }

    public void SimulateDeviceRemoved()
    {
        lock (_lock)
        {
            IsOpen = false;
            _rx.Writer.TryComplete();
        }
    }

    /// <summary>Fails the pending (or next) read with the requested classified error.</summary>
    public void SimulateReadError(SerialErrorKind kind)
    {
        lock (_lock)
        {
            _pendingReadError = kind;
            _rx.Writer.TryComplete();
        }
    }

    public ValueTask DisposeAsync()
    {
        DisposeCallCount++;
        if (ThrowOnDispose)
        {
            throw new InvalidOperationException("dispose failed");
        }

        lock (_lock)
        {
            IsOpen = false;
            _closing = true;
            _rx.Writer.TryComplete();
        }

        return ValueTask.CompletedTask;
    }

    private int DequeueLocked(Memory<byte> buffer)
    {
        var chunk = _pendingReads.Peek();
        var count = Math.Min(buffer.Length, chunk.Length);
        chunk.AsSpan(0, count).CopyTo(buffer.Span);
        if (count == chunk.Length)
        {
            _pendingReads.Dequeue();
        }
        else
        {
            _pendingReads.Dequeue();
            _pendingReads.Enqueue(chunk[count..]);
        }

        return count;
    }

    private void SetPins(PinSignals pins, bool raiseChanged)
    {
        if (CurrentPins == pins)
        {
            return;
        }

        CurrentPins = pins;
        if (raiseChanged)
        {
            PinChanged?.Invoke(this, pins);
        }
    }
}

/// <summary>Creates a fresh <see cref="FakeSerialTransport"/> per open, as the real backend does.</summary>
internal sealed class FakeSerialTransportFactory : ISerialTransportFactory
{
    private readonly Lock _lock = new();
    private readonly List<FakeSerialTransport> _created = [];

    public TimeProvider? DelayProvider { get; set; }

    public TimeSpan OpenDelay { get; set; }

    public TimeSpan WriteDelay { get; set; }

    public Task? WriteGate { get; set; }

    public bool EchoWrites { get; set; }

    public Func<int, SerialErrorKind?>? OpenErrorForIndex { get; set; }

    public IReadOnlyList<FakeSerialTransport> Created
    {
        get
        {
            lock (_lock)
            {
                return [.. _created];
            }
        }
    }

    public FakeSerialTransport? Last
    {
        get
        {
            lock (_lock)
            {
                return _created.Count == 0 ? null : _created[^1];
            }
        }
    }

    public ISerialTransport Create()
    {
        var transport = new FakeSerialTransport
        {
            OpenDelay = OpenDelay,
            WriteDelay = WriteDelay,
            WriteGate = WriteGate,
            DelayProvider = DelayProvider,
            EchoWrites = EchoWrites,
            OpenError = null,
        };

        int index;
        lock (_lock)
        {
            index = _created.Count;
            _created.Add(transport);
        }

        transport.OpenError = OpenErrorForIndex?.Invoke(index);
        return transport;
    }
}
