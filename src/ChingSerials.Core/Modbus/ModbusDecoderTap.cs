using System.Buffers.Binary;
using ChingSerials.Core.Session;

namespace ChingSerials.Core.Modbus;

/// <summary>
/// Strictly passive Modbus RTU frame decoder tap driven by raw pre-framing bytes (<see cref="ISessionByteTap"/>).
/// Owns a dedicated <see cref="ModbusRtuFramer"/> so decoding is completely independent of viewport
/// display framing (Text newline / Hex idle timeout) and costs zero CPU while no consumer is active.
/// </summary>
public sealed class ModbusDecoderTap : IModbusDecoderTap
{
    public const int DefaultCapacity = 500;
    public const string TapId = "modbus-decoder";
    private static readonly TimeSpan _pendingRequestTtl = TimeSpan.FromSeconds(5);

    private readonly Lock _lock = new();
    private readonly ModbusDecodedFrame[] _ring;
    private readonly ModbusRtuFramer _framer;

    private int _head;
    private int _count;
    private long _lastBackfilledSourceSeq = -1;
    private ModbusPendingRequest? _lastPending;
    private int _consumerCount;
    private bool _disposed;

    public ModbusDecoderTap(int capacity = DefaultCapacity)
    {
        if (capacity < 16)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "Capacity must be at least 16.");
        }

        _ring = new ModbusDecodedFrame[capacity];
        _framer = new ModbusRtuFramer(OnFramedPacket);
    }

    public string Id => TapId;

    public bool IsEnabled => Volatile.Read(ref _consumerCount) > 0 && !Volatile.Read(ref _disposed);

    public event EventHandler<ModbusDecodedFrame>? FrameDecoded;

    public event EventHandler? Cleared;

    public IDisposable AcquireConsumer()
    {
        Interlocked.Increment(ref _consumerCount);
        return new ConsumerLease(this);
    }

    public void OnBytes(in RawByteChunk chunk)
    {
        if (!IsEnabled)
        {
            return;
        }

        _framer.Feed(in chunk);
    }

    /// <summary>
    /// Re-frames and decodes a historical <see cref="IRawFrameStore"/> snapshot (e.g. when the user
    /// opens the Modbus decoder mid-session), even if the session was previously in Text framing mode.
    /// </summary>
    public void Backfill(IReadOnlyList<DataFrame> frames, int baudRate = 115200)
    {
        ArgumentNullException.ThrowIfNull(frames);
        if (frames.Count == 0 || Volatile.Read(ref _disposed))
        {
            return;
        }

        long maxSeq;
        lock (_lock)
        {
            maxSeq = _lastBackfilledSourceSeq;
        }

        using var replayFramer = new ModbusRtuFramer(OnFramedPacket);
        long newMaxSeq = maxSeq;
        for (var i = 0; i < frames.Count; i++)
        {
            var f = frames[i];
            if (f.Direction == FrameDirection.Marker || f.Payload.IsEmpty)
            {
                continue;
            }

            if (f.SequenceId > 0 && f.SequenceId <= maxSeq)
            {
                continue;
            }

            if (f.SequenceId > newMaxSeq)
            {
                newMaxSeq = f.SequenceId;
            }

            replayFramer.Feed(new RawByteChunk(f.Timestamp, f.Direction, f.Payload, baudRate, f.ChannelId));
        }

        replayFramer.FlushAll();

        lock (_lock)
        {
            if (newMaxSeq > _lastBackfilledSourceSeq)
            {
                _lastBackfilledSourceSeq = newMaxSeq;
            }
        }
    }

    public IReadOnlyList<ModbusDecodedFrame> GetFrames()
    {
        lock (_lock)
        {
            if (_count == 0)
            {
                return [];
            }

            var snapshot = new ModbusDecodedFrame[_count];
            for (var i = 0; i < _count; i++)
            {
                snapshot[i] = _ring[(_head + i) % _ring.Length];
            }

            return snapshot;
        }
    }

    public void Clear()
    {
        _framer.Reset();
        lock (_lock)
        {
            Array.Clear(_ring, 0, _ring.Length);
            _head = 0;
            _count = 0;
            _lastPending = null;
        }

        Cleared?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (Volatile.Read(ref _disposed))
        {
            return;
        }

        Volatile.Write(ref _disposed, true);
        _framer.Dispose();
    }

    /// <summary>Forces any buffered partial RTU frame to flush immediately (useful in deterministic tests).</summary>
    internal void FlushPending() => _framer.FlushAll();

    private void ReleaseConsumer()
    {
        var remaining = Interlocked.Decrement(ref _consumerCount);
        if (remaining <= 0)
        {
            // Reset partial framing state when the last observer detaches so stale bytes never bleed later.
            _framer.Reset();
        }
    }

    private void OnFramedPacket(DataFrame frame)
    {
        ModbusPendingRequest? pending;
        lock (_lock)
        {
            pending = _lastPending;
            if (pending is { } p && (frame.Timestamp - p.TimestampUtc).Duration() > _pendingRequestTtl)
            {
                _lastPending = null;
                pending = null;
            }
        }

        var decoded = ModbusRtuCodec.TryDecode(frame, pending);
        if (decoded is null)
        {
            return;
        }

        lock (_lock)
        {
            if (decoded.Kind == ModbusFrameKind.Request
                && Enum.IsDefined((ModbusFunctionCode)decoded.FunctionCodeRaw)
                && decoded.StartAddress.HasValue)
            {
                var fc = (ModbusFunctionCode)decoded.FunctionCodeRaw;
                ushort singleVal = 0;
                if (fc is ModbusFunctionCode.WriteSingleCoil or ModbusFunctionCode.WriteSingleRegister
                    && decoded.RawBytes.Length >= 6)
                {
                    singleVal = BinaryPrimitives.ReadUInt16BigEndian(decoded.RawBytes.AsSpan(4, 2));
                }

                _lastPending = new ModbusPendingRequest(
                    decoded.SlaveId,
                    fc,
                    decoded.StartAddress.Value,
                    decoded.Quantity ?? 1,
                    singleVal,
                    decoded.ChannelId,
                    decoded.Timestamp);
            }
            else if (decoded.Kind is ModbusFrameKind.Response or ModbusFrameKind.Exception
                && _lastPending is { } p
                && p.SlaveId == decoded.SlaveId
                && ((byte)p.FunctionCode == decoded.FunctionCodeRaw || ((byte)p.FunctionCode | 0x80) == decoded.FunctionCodeRaw))
            {
                _lastPending = null;
            }

            if (_count < _ring.Length)
            {
                _ring[(_head + _count) % _ring.Length] = decoded;
                _count++;
            }
            else
            {
                _ring[_head] = decoded;
                _head = (_head + 1) % _ring.Length;
            }
        }

        FrameDecoded?.Invoke(this, decoded);
    }

    private sealed class ConsumerLease(ModbusDecoderTap owner) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.ReleaseConsumer();
            }
        }
    }
}
