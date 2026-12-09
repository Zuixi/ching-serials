using System.Buffers.Binary;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Session;

namespace ChingSerials.Core.Modbus;

/// <summary>
/// Dedicated Modbus RTU wire framer operating on raw pre-framing serial byte chunks.
/// Decouples Modbus RTU frame boundaries from viewport display framing (Text newline / Hex timeout)
/// by combining baud-rate t3.5 silent-interval framing, 256-byte ADU cap, and CRC16-validated
/// early PDU boundary splitting for back-to-back bus traffic.
/// </summary>
public sealed class ModbusRtuFramer : IDisposable
{
    public const int MaxAduBytes = 256;
    private const int MinAduBytes = 5;

    private readonly Action<DataFrame> _onFrame;
    private readonly Lock _lock = new();
    private readonly Dictionary<int, LaneBuffer> _lanes = [];
    private readonly Timer _idleTimer;

    private long _sequenceId;
    private bool _timerArmed;
    private bool _disposed;

    public ModbusRtuFramer(Action<DataFrame> onFrame)
    {
        ArgumentNullException.ThrowIfNull(onFrame);
        _onFrame = onFrame;
        _idleTimer = new Timer(OnIdleTimerTick, null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>
    /// Computes the Modbus over Serial Line V1.02 t3.5 silent interval for a given baud rate.
    /// Above 19,200 bps the spec fixes t3.5 at 1.75 ms (rounded up to 2 ms for OS timers).
    /// </summary>
    public static TimeSpan ComputeT35(int baudRate)
    {
        if (baudRate > 19_200)
        {
            return TimeSpan.FromMilliseconds(2);
        }

        var safeBaud = Math.Max(300, baudRate);
        // 3.5 characters * 11 bits/character = 38.5 bit-times -> 38,500 ms / baudRate.
        var ms = (int)Math.Ceiling(38_500.0 / safeBaud);
        return TimeSpan.FromMilliseconds(Math.Max(2, ms));
    }

    public void Feed(in RawByteChunk chunk)
    {
        if (chunk.Bytes.IsEmpty)
        {
            return;
        }

        // TX chunks originate as complete atomic writes from PortSession.
        if (chunk.Direction == FrameDirection.Tx)
        {
            var txBytes = chunk.Bytes.ToArray();
            var seq = Interlocked.Increment(ref _sequenceId);
            _onFrame(new DataFrame(seq, chunk.Timestamp, FrameDirection.Tx, txBytes, chunk.ChannelId));
            return;
        }

        List<DataFrame>? ready = null;
        var t35 = ComputeT35(chunk.BaudRate);
        var laneKey = ((int)chunk.Direction << 8) | chunk.ChannelId;

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            if (!_lanes.TryGetValue(laneKey, out var lane))
            {
                lane = new LaneBuffer(chunk.Direction, chunk.ChannelId);
                _lanes[laneKey] = lane;
            }

            if (lane.Length > 0 && (chunk.Timestamp - lane.LastByteTimestamp) > t35)
            {
                ready ??= [];
                FlushLaneLocked(lane, ready);
            }

            var span = chunk.Bytes.Span;
            var offset = 0;
            while (offset < span.Length)
            {
                var free = MaxAduBytes - lane.Length;
                var toCopy = Math.Min(free, span.Length - offset);
                span.Slice(offset, toCopy).CopyTo(lane.Buffer.AsSpan(lane.Length, toCopy));
                lane.Length += toCopy;
                offset += toCopy;
                lane.LastByteTimestamp = chunk.Timestamp;
                lane.T35 = t35;

                // Extract as many CRC-verified complete Modbus RTU frames as are present in the buffer
                // (cleanly splits back-to-back frames that arrive in a single OS read chunk).
                while (TryExtractCompleteFrameLength(lane.Buffer.AsSpan(0, lane.Length), out var frameLen))
                {
                    ready ??= [];
                    var frameBytes = lane.Buffer.AsSpan(0, frameLen).ToArray();
                    var seq = Interlocked.Increment(ref _sequenceId);
                    ready.Add(new DataFrame(seq, lane.LastByteTimestamp, lane.Direction, frameBytes, lane.ChannelId));

                    var remaining = lane.Length - frameLen;
                    if (remaining > 0)
                    {
                        Buffer.BlockCopy(lane.Buffer, frameLen, lane.Buffer, 0, remaining);
                    }

                    lane.Length = remaining;
                }

                // Enforce 256-byte Modbus RTU ADU ceiling so unframed noise never grows unboundedly.
                if (lane.Length >= MaxAduBytes)
                {
                    ready ??= [];
                    FlushLaneLocked(lane, ready);
                }
            }

            if (lane.Length > 0)
            {
                lane.IdleDeadlineTickMs = Environment.TickCount64 + Math.Max(2L, (long)t35.TotalMilliseconds);
                ArmTimerLocked();
            }
        }

        EmitBatch(ready);
    }

    public void FlushAll()
    {
        List<DataFrame>? ready = null;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            foreach (var lane in _lanes.Values)
            {
                if (lane.Length > 0)
                {
                    ready ??= [];
                    FlushLaneLocked(lane, ready);
                }
            }

            DisarmTimerLocked();
        }

        EmitBatch(ready);
    }

    public void Reset()
    {
        lock (_lock)
        {
            foreach (var lane in _lanes.Values)
            {
                lane.Length = 0;
            }

            DisarmTimerLocked();
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _lanes.Clear();
            _timerArmed = false;
        }

        _idleTimer.Dispose();
    }

    private void OnIdleTimerTick(object? state)
    {
        List<DataFrame>? ready = null;
        var nowTick = Environment.TickCount64;

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            long nextDelayMs = long.MaxValue;
            foreach (var lane in _lanes.Values)
            {
                if (lane.Length == 0)
                {
                    continue;
                }

                var remaining = lane.IdleDeadlineTickMs - nowTick;
                if (remaining <= 0)
                {
                    ready ??= [];
                    FlushLaneLocked(lane, ready);
                }
                else if (remaining < nextDelayMs)
                {
                    nextDelayMs = remaining;
                }
            }

            if (nextDelayMs < long.MaxValue)
            {
                _timerArmed = true;
                _idleTimer.Change(Math.Max(2, (int)Math.Min(nextDelayMs, int.MaxValue)), Timeout.Infinite);
            }
            else
            {
                _timerArmed = false;
            }
        }

        EmitBatch(ready);
    }

    private void ArmTimerLocked()
    {
        if (_disposed || _timerArmed)
        {
            return;
        }

        var nowTick = Environment.TickCount64;
        long minDelay = long.MaxValue;
        foreach (var lane in _lanes.Values)
        {
            if (lane.Length > 0)
            {
                var d = Math.Max(2L, lane.IdleDeadlineTickMs - nowTick);
                if (d < minDelay)
                {
                    minDelay = d;
                }
            }
        }

        if (minDelay < long.MaxValue)
        {
            _timerArmed = true;
            _idleTimer.Change((int)Math.Min(minDelay, int.MaxValue), Timeout.Infinite);
        }
    }

    private void DisarmTimerLocked()
    {
        if (_timerArmed)
        {
            _timerArmed = false;
            _idleTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    private void FlushLaneLocked(LaneBuffer lane, List<DataFrame> target)
    {
        if (lane.Length == 0)
        {
            return;
        }

        var payload = lane.Buffer.AsSpan(0, lane.Length).ToArray();
        lane.Length = 0;
        var seq = Interlocked.Increment(ref _sequenceId);
        target.Add(new DataFrame(seq, lane.LastByteTimestamp, lane.Direction, payload, lane.ChannelId));
    }

    private void EmitBatch(List<DataFrame>? frames)
    {
        if (frames is null)
        {
            return;
        }

        for (var i = 0; i < frames.Count; i++)
        {
            _onFrame(frames[i]);
        }
    }

    private static bool TryExtractCompleteFrameLength(ReadOnlySpan<byte> buf, out int frameLen)
    {
        frameLen = 0;
        if (buf.Length < MinAduBytes)
        {
            return false;
        }

        var fcRaw = buf[1];

        // Exception frame: [Slave][FC|0x80][ExCode][CRCLo][CRCHi]
        if ((fcRaw & 0x80) != 0)
        {
            if (HasValidCrc(buf[..5]))
            {
                frameLen = 5;
                return true;
            }

            return false;
        }

        switch ((ModbusFunctionCode)fcRaw)
        {
            case ModbusFunctionCode.ReadCoils:
            case ModbusFunctionCode.ReadDiscreteInputs:
                {
                    var respLen = 5 + buf[2];
                    if (buf[2] >= 1 && respLen <= MaxAduBytes && buf.Length >= respLen && HasValidCrc(buf[..respLen]))
                    {
                        frameLen = respLen;
                        return true;
                    }

                    if (buf.Length >= 8 && HasValidCrc(buf[..8]))
                    {
                        frameLen = 8;
                        return true;
                    }

                    return false;
                }

            case ModbusFunctionCode.ReadHoldingRegisters:
            case ModbusFunctionCode.ReadInputRegisters:
                {
                    var byteCount = buf[2];
                    var respLen = 5 + byteCount;
                    if (byteCount >= 2 && (byteCount % 2) == 0 && respLen <= MaxAduBytes && buf.Length >= respLen && HasValidCrc(buf[..respLen]))
                    {
                        frameLen = respLen;
                        return true;
                    }

                    if (buf.Length >= 8 && HasValidCrc(buf[..8]))
                    {
                        frameLen = 8;
                        return true;
                    }

                    return false;
                }

            case ModbusFunctionCode.WriteSingleCoil:
            case ModbusFunctionCode.WriteSingleRegister:
                if (buf.Length >= 8 && HasValidCrc(buf[..8]))
                {
                    frameLen = 8;
                    return true;
                }

                return false;

            case ModbusFunctionCode.WriteMultipleCoils:
            case ModbusFunctionCode.WriteMultipleRegisters:
                if (buf.Length >= 8 && HasValidCrc(buf[..8]))
                {
                    frameLen = 8;
                    return true;
                }

                if (buf.Length >= 7)
                {
                    var reqLen = 9 + buf[6];
                    if (buf[6] >= 1 && reqLen <= MaxAduBytes && buf.Length >= reqLen && HasValidCrc(buf[..reqLen]))
                    {
                        frameLen = reqLen;
                        return true;
                    }
                }

                return false;

            default:
                return false;
        }
    }

    private static bool HasValidCrc(ReadOnlySpan<byte> frame)
    {
        var expected = Crc16ModbusChecksum.ComputeValue(frame[..^2]);
        var actual = BinaryPrimitives.ReadUInt16LittleEndian(frame[^2..]);
        return expected == actual;
    }

    private sealed class LaneBuffer(FrameDirection direction, byte channelId)
    {
        public FrameDirection Direction { get; } = direction;

        public byte ChannelId { get; } = channelId;

        public byte[] Buffer { get; } = new byte[MaxAduBytes];

        public int Length { get; set; }

        public DateTimeOffset LastByteTimestamp { get; set; }

        public TimeSpan T35 { get; set; } = TimeSpan.FromMilliseconds(4);

        public long IdleDeadlineTickMs { get; set; }
    }
}
