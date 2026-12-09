using System.Buffers.Binary;
using ChingSerials.Core.Session;

namespace ChingSerials.Core.Modbus;

/// <summary>
/// Strictly passive Modbus RTU frame decoder tap driven by raw pre-framing bytes (<see cref="ISessionByteTap"/>).
/// Owns a dedicated <see cref="ModbusRtuFramer"/> so live decoding is completely independent of viewport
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
    private DateTimeOffset? _firstLiveTimestamp;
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
        _framer = new ModbusRtuFramer(OnLiveFramedPacket);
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
    /// Best-effort re-framing and decoding of historical <see cref="IRawFrameStore"/> frames captured
    /// before the decoder view was opened. Because historical store frames carry display-framing
    /// timestamps (e.g. Text newline splits separated by &gt; t3.5), live capture always uses
    /// pre-framing <see cref="ISessionByteTap"/> chunks. Safe to invoke on a background thread.
    /// </summary>
    public void Backfill(IReadOnlyList<DataFrame> frames, int baudRate = 115200)
    {
        ArgumentNullException.ThrowIfNull(frames);
        if (frames.Count == 0 || Volatile.Read(ref _disposed))
        {
            return;
        }

        long maxSeq;
        DateTimeOffset? liveCutoff;
        lock (_lock)
        {
            maxSeq = _lastBackfilledSourceSeq;
            liveCutoff = _firstLiveTimestamp;
        }

        var localDecoded = new List<ModbusDecodedFrame>();
        ModbusPendingRequest? localPending = null;

        void OnReplayPacket(DataFrame replayed, bool crcVerified)
        {
            if (localPending is { } p && (replayed.Timestamp - p.TimestampUtc).Duration() > _pendingRequestTtl)
            {
                localPending = null;
            }

            var decoded = ModbusRtuCodec.TryDecode(replayed, localPending, crcVerified);
            if (decoded is null)
            {
                return;
            }

            UpdatePending(ref localPending, decoded);
            localDecoded.Add(decoded);
        }

        using var replayFramer = new ModbusRtuFramer(OnReplayPacket);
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

            if (liveCutoff.HasValue && f.Timestamp >= liveCutoff.Value)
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
            if (_disposed)
            {
                return;
            }

            if (newMaxSeq > _lastBackfilledSourceSeq)
            {
                _lastBackfilledSourceSeq = newMaxSeq;
            }

            if (localDecoded.Count == 0)
            {
                return;
            }

            // Merge backfilled frames strictly BEFORE any live frames captured while backfill ran,
            // filtering out anything at or after _firstLiveTimestamp to prevent duplicates.
            var cutoff = _firstLiveTimestamp;
            var filteredCount = 0;
            for (var i = 0; i < localDecoded.Count; i++)
            {
                if (!cutoff.HasValue || localDecoded[i].Timestamp < cutoff.Value)
                {
                    localDecoded[filteredCount++] = localDecoded[i];
                }
            }

            if (filteredCount == 0)
            {
                return;
            }

            var existingCount = _count;
            var capacity = _ring.Length;
            var total = filteredCount + existingCount;

            if (existingCount == 0)
            {
                var start = Math.Max(0, filteredCount - capacity);
                for (var i = start; i < filteredCount; i++)
                {
                    AppendLocked(localDecoded[i]);
                }
            }
            else
            {
                // Preserve chronological order: [older backfill..., existing live...], capped to ring capacity.
                var existing = new ModbusDecodedFrame[existingCount];
                for (var i = 0; i < existingCount; i++)
                {
                    existing[i] = _ring[(_head + i) % capacity];
                }

                Array.Clear(_ring, 0, capacity);
                _head = 0;
                _count = 0;

                var skip = Math.Max(0, total - capacity);
                for (var i = skip; i < filteredCount; i++)
                {
                    AppendLocked(localDecoded[i]);
                }

                var liveStart = Math.Max(0, skip - filteredCount);
                for (var i = liveStart; i < existingCount; i++)
                {
                    AppendLocked(existing[i]);
                }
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
            _firstLiveTimestamp = null;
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

    /// <summary>Forces any buffered partial RTU frame to flush immediately (before a new transaction or in tests).</summary>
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

    private void OnLiveFramedPacket(DataFrame frame, bool crcVerified)
    {
        ModbusDecodedFrame? decoded;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            if (_lastPending is { } p && (frame.Timestamp - p.TimestampUtc).Duration() > _pendingRequestTtl)
            {
                _lastPending = null;
            }

            decoded = ModbusRtuCodec.TryDecode(frame, _lastPending, crcVerified);
            if (decoded is null)
            {
                return;
            }

            _firstLiveTimestamp ??= decoded.Timestamp;
            UpdatePending(ref _lastPending, decoded);
            AppendLocked(decoded);
        }

        FrameDecoded?.Invoke(this, decoded);
    }

    private void AppendLocked(ModbusDecodedFrame decoded)
    {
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

    private static void UpdatePending(ref ModbusPendingRequest? pending, ModbusDecodedFrame decoded)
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

            pending = new ModbusPendingRequest(
                decoded.SlaveId,
                fc,
                decoded.StartAddress.Value,
                decoded.Quantity ?? 1,
                singleVal,
                decoded.ChannelId,
                decoded.Timestamp);
        }
        else if (decoded.Kind is ModbusFrameKind.Response or ModbusFrameKind.Exception
            && pending is { } p
            && p.SlaveId == decoded.SlaveId
            && ((byte)p.FunctionCode == decoded.FunctionCodeRaw || ((byte)p.FunctionCode | 0x80) == decoded.FunctionCodeRaw))
        {
            pending = null;
        }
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
