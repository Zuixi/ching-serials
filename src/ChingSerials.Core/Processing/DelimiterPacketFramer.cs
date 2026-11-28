namespace ChingSerials.Core.Processing;

public sealed class DelimiterPacketFramer : IPacketFramer
{
    private readonly byte _delimiterByte;
    private readonly TimeSpan _fallbackTimeout;
    private readonly int _maxFrameBytes;

    private byte[] _buffer;
    private int _length;
    private DateTimeOffset _pendingTimestamp;
    private bool _pendingTrailingCrFlush;

    public DelimiterPacketFramer(
        byte delimiterByte = (byte)'\n',
        int fallbackTimeoutMs = 100,
        int maxFrameBytes = 4096)
    {
        if (fallbackTimeoutMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(fallbackTimeoutMs), "Fallback timeout must be positive.");
        }

        if (maxFrameBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxFrameBytes), "MaxFrameBytes must be positive.");
        }

        _delimiterByte = delimiterByte;
        _fallbackTimeout = TimeSpan.FromMilliseconds(fallbackTimeoutMs);
        _maxFrameBytes = maxFrameBytes;
        _buffer = new byte[Math.Min(maxFrameBytes, 512)];
    }

    public bool HasPendingData => _length > 0;

    public TimeSpan? NextFlushDelay => _length > 0 ? _fallbackTimeout : null;

    public void Feed(ReadOnlySpan<byte> chunk, DateTimeOffset timestamp, Action<ReadOnlyMemory<byte>, DateTimeOffset> emit)
    {
        ArgumentNullException.ThrowIfNull(emit);

        if (chunk.IsEmpty)
        {
            return;
        }

        var index = 0;

        // If delimiter is '\r' and the previous chunk ended with '\r', check whether this chunk starts with '\n'.
        if (_pendingTrailingCrFlush)
        {
            _pendingTrailingCrFlush = false;
            if (chunk[0] == (byte)'\n')
            {
                AppendByte((byte)'\n', timestamp);
                index = 1;
            }

            EmitBuffered(emit);
        }

        while (index < chunk.Length)
        {
            var b = chunk[index++];
            AppendByte(b, timestamp);

            if (b == _delimiterByte)
            {
                if (_delimiterByte == (byte)'\r')
                {
                    if (index < chunk.Length && chunk[index] == (byte)'\n')
                    {
                        if (_length < _maxFrameBytes)
                        {
                            AppendByte(chunk[index++], timestamp);
                        }

                        EmitBuffered(emit);
                        continue;
                    }

                    if (index == chunk.Length && _length < _maxFrameBytes)
                    {
                        // Wait for next byte (or Flush) so split CRLF stays in one frame without a blank line.
                        _pendingTrailingCrFlush = true;
                        continue;
                    }
                }

                EmitBuffered(emit);
                continue;
            }

            if (_length >= _maxFrameBytes)
            {
                EmitBuffered(emit);
            }
        }
    }

    public void Flush(Action<ReadOnlyMemory<byte>, DateTimeOffset> emit)
    {
        ArgumentNullException.ThrowIfNull(emit);
        _pendingTrailingCrFlush = false;

        if (_length == 0)
        {
            return;
        }

        EmitBuffered(emit);
    }

    public void Reset()
    {
        _length = 0;
        _pendingTrailingCrFlush = false;
    }

    private void AppendByte(byte value, DateTimeOffset timestamp)
    {
        if (_length == 0)
        {
            _pendingTimestamp = timestamp;
        }

        if (_length == _buffer.Length)
        {
            var newSize = Math.Min(_maxFrameBytes, Math.Max(_buffer.Length * 2, _length + 1));
            Array.Resize(ref _buffer, newSize);
        }

        _buffer[_length++] = value;
    }

    private void EmitBuffered(Action<ReadOnlyMemory<byte>, DateTimeOffset> emit)
    {
        if (_length == 0)
        {
            return;
        }

        var payload = new byte[_length];
        Buffer.BlockCopy(_buffer, 0, payload, 0, _length);
        var ts = _pendingTimestamp;
        _length = 0;
        emit(payload, ts);
    }
}
