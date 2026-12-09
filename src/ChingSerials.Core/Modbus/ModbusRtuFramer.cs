using System.Buffers.Binary;
using System.Runtime.InteropServices;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Session;

namespace ChingSerials.Core.Modbus;

/// <summary>
/// Dedicated Modbus RTU wire framer operating on raw pre-framing serial byte chunks.
/// Decouples Modbus RTU frame boundaries from viewport display framing (Text newline / Hex timeout)
/// by combining baud-rate t3.5 silent-interval framing, 256-byte ADU cap, and O(1) incremental
/// prefix-CRC16 PDU boundary splitting for back-to-back bus traffic.
/// </summary>
public sealed class ModbusRtuFramer : IDisposable
{
    public const int MaxAduBytes = 256;
    private const int MinAduBytes = 5;

    private readonly Action<DataFrame, bool> _onFrame;
    private readonly Lock _lock = new();
    private readonly Dictionary<int, LaneBuffer> _lanes = [];
    private readonly Timer _idleTimer;

    private long _sequenceId;
    private bool _timerArmed;
    private long _armedDeadlineTickMs = long.MaxValue;
    private bool _disposed;

    public ModbusRtuFramer(Action<DataFrame> onFrame)
        : this((frame, _) => onFrame(frame))
    {
        ArgumentNullException.ThrowIfNull(onFrame);
    }

    internal ModbusRtuFramer(Action<DataFrame, bool> onFrame)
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
            var txBytes = ExtractOrCopyBytes(chunk.Bytes);
            // Interlocked because TX runs lock-free while RX increments under _lock.
            var seq = Interlocked.Increment(ref _sequenceId);
            _onFrame(new DataFrame(seq, chunk.Timestamp, FrameDirection.Tx, txBytes, chunk.ChannelId), false);
            return;
        }

        List<(DataFrame Frame, bool CrcVerified)>? ready = null;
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
                lane.Append(span.Slice(offset, toCopy));
                offset += toCopy;
                lane.LastByteTimestamp = chunk.Timestamp;

                // Extract as many CRC-verified complete Modbus RTU frames as are present in the buffer
                // using O(1) prefix-CRC lookup (cleanly splits back-to-back frames in one OS chunk).
                while (TryExtractCompleteFrameLength(lane, out var frameLen))
                {
                    ready ??= [];
                    var frameBytes = lane.Buffer.AsSpan(0, frameLen).ToArray();
                    var seq = Interlocked.Increment(ref _sequenceId);
                    ready.Add((new DataFrame(seq, lane.LastByteTimestamp, lane.Direction, frameBytes, lane.ChannelId), true));
                    lane.ConsumePrefix(frameLen);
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
                var deadline = Environment.TickCount64 + Math.Max(2L, (long)t35.TotalMilliseconds);
                lane.IdleDeadlineTickMs = deadline;
                ArmTimerLocked(deadline);
            }
        }

        EmitBatch(ready);
    }

    public void FlushAll()
    {
        List<(DataFrame Frame, bool CrcVerified)>? ready = null;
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
                lane.Clear();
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
            _armedDeadlineTickMs = long.MaxValue;
        }

        _idleTimer.Dispose();
    }

    private void OnIdleTimerTick(object? state)
    {
        List<(DataFrame Frame, bool CrcVerified)>? ready = null;
        var nowTick = Environment.TickCount64;

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            var nextDeadlineTick = long.MaxValue;
            foreach (var lane in _lanes.Values)
            {
                if (lane.Length == 0)
                {
                    continue;
                }

                if (lane.IdleDeadlineTickMs <= nowTick)
                {
                    ready ??= [];
                    FlushLaneLocked(lane, ready);
                }
                else if (lane.IdleDeadlineTickMs < nextDeadlineTick)
                {
                    nextDeadlineTick = lane.IdleDeadlineTickMs;
                }
            }

            if (nextDeadlineTick < long.MaxValue)
            {
                var delay = Math.Max(2L, nextDeadlineTick - nowTick);
                _timerArmed = true;
                _armedDeadlineTickMs = nextDeadlineTick;
                _idleTimer.Change((int)Math.Min(delay, int.MaxValue), Timeout.Infinite);
            }
            else
            {
                _timerArmed = false;
                _armedDeadlineTickMs = long.MaxValue;
            }
        }

        EmitBatch(ready);
    }

    private void ArmTimerLocked(long laneDeadlineTickMs)
    {
        if (_disposed)
        {
            return;
        }

        if (_timerArmed && laneDeadlineTickMs >= _armedDeadlineTickMs)
        {
            return;
        }

        var delay = Math.Max(2L, laneDeadlineTickMs - Environment.TickCount64);
        _timerArmed = true;
        _armedDeadlineTickMs = laneDeadlineTickMs;
        _idleTimer.Change((int)Math.Min(delay, int.MaxValue), Timeout.Infinite);
    }

    private void DisarmTimerLocked()
    {
        if (_timerArmed)
        {
            _timerArmed = false;
            _armedDeadlineTickMs = long.MaxValue;
            _idleTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    private void FlushLaneLocked(LaneBuffer lane, List<(DataFrame Frame, bool CrcVerified)> target)
    {
        if (lane.Length == 0)
        {
            return;
        }

        var crcVerified = lane.Length >= 4 && HasValidCrc(lane, lane.Length);
        var payload = lane.Buffer.AsSpan(0, lane.Length).ToArray();
        lane.Clear();
        var seq = Interlocked.Increment(ref _sequenceId);
        target.Add((new DataFrame(seq, lane.LastByteTimestamp, lane.Direction, payload, lane.ChannelId), crcVerified));
    }

    private void EmitBatch(List<(DataFrame Frame, bool CrcVerified)>? frames)
    {
        if (frames is null)
        {
            return;
        }

        for (var i = 0; i < frames.Count; i++)
        {
            var item = frames[i];
            _onFrame(item.Frame, item.CrcVerified);
        }
    }

    private static byte[] ExtractOrCopyBytes(ReadOnlyMemory<byte> memory)
    {
        if (MemoryMarshal.TryGetArray(memory, out var seg)
            && seg.Array is not null
            && seg.Offset == 0
            && seg.Count == seg.Array.Length)
        {
            return seg.Array;
        }

        return memory.ToArray();
    }

    private static bool TryExtractCompleteFrameLength(LaneBuffer lane, out int frameLen)
    {
        frameLen = 0;
        var len = lane.Length;
        if (len < MinAduBytes)
        {
            return false;
        }

        var buf = lane.Buffer;
        var fcRaw = buf[1];

        // Exception frame: [Slave][FC|0x80][ExCode][CRCLo][CRCHi]
        if ((fcRaw & 0x80) != 0)
        {
            if (HasValidCrc(lane, 5))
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
                    if (buf[2] >= 1 && respLen <= MaxAduBytes && len >= respLen && HasValidCrc(lane, respLen))
                    {
                        frameLen = respLen;
                        return true;
                    }

                    if (len >= 8 && HasValidCrc(lane, 8))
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
                    if (byteCount >= 2 && (byteCount % 2) == 0 && respLen <= MaxAduBytes && len >= respLen && HasValidCrc(lane, respLen))
                    {
                        frameLen = respLen;
                        return true;
                    }

                    if (len >= 8 && HasValidCrc(lane, 8))
                    {
                        frameLen = 8;
                        return true;
                    }

                    return false;
                }

            case ModbusFunctionCode.WriteSingleCoil:
            case ModbusFunctionCode.WriteSingleRegister:
                if (len >= 8 && HasValidCrc(lane, 8))
                {
                    frameLen = 8;
                    return true;
                }

                return false;

            case ModbusFunctionCode.WriteMultipleCoils:
            case ModbusFunctionCode.WriteMultipleRegisters:
                if (len >= 8 && HasValidCrc(lane, 8))
                {
                    frameLen = 8;
                    return true;
                }

                if (len >= 7)
                {
                    var reqLen = 9 + buf[6];
                    if (buf[6] >= 1 && reqLen <= MaxAduBytes && len >= reqLen && HasValidCrc(lane, reqLen))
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

    private static bool HasValidCrc(LaneBuffer lane, int length)
    {
        var expected = lane.CrcAt[length - 2];
        var actual = BinaryPrimitives.ReadUInt16LittleEndian(lane.Buffer.AsSpan(length - 2, 2));
        return expected == actual;
    }

    private sealed class LaneBuffer
    {
        public LaneBuffer(FrameDirection direction, byte channelId)
        {
            Direction = direction;
            ChannelId = channelId;
            CrcAt[0] = 0xFFFF;
        }

        public FrameDirection Direction { get; }

        public byte ChannelId { get; }

        public byte[] Buffer { get; } = new byte[MaxAduBytes];

        // Prefix CRC table: CrcAt[k] == CRC16-Modbus(Buffer[0..k]), making any prefix check O(1).
        public ushort[] CrcAt { get; } = new ushort[MaxAduBytes + 1];

        public int Length { get; private set; }

        public DateTimeOffset LastByteTimestamp { get; set; }

        public long IdleDeadlineTickMs { get; set; }

        public void Append(ReadOnlySpan<byte> data)
        {
            var pos = Length;
            var crc = CrcAt[pos];
            for (var i = 0; i < data.Length; i++)
            {
                var b = data[i];
                Buffer[pos + i] = b;
                crc = Crc16ModbusChecksum.Step(crc, b);
                CrcAt[pos + i + 1] = crc;
            }

            Length = pos + data.Length;
        }

        public void ConsumePrefix(int count)
        {
            var remaining = Length - count;
            if (remaining <= 0)
            {
                Length = 0;
                return;
            }

            System.Buffer.BlockCopy(Buffer, count, Buffer, 0, remaining);
            Length = remaining;

            // Tail is bounded by MaxAduBytes (256 B); prefix CRC for the next ADU must restart from 0xFFFF.
            ushort crc = 0xFFFF;
            for (var i = 0; i < remaining; i++)
            {
                crc = Crc16ModbusChecksum.Step(crc, Buffer[i]);
                CrcAt[i + 1] = crc;
            }
        }

        public void Clear() => Length = 0;
    }
}
