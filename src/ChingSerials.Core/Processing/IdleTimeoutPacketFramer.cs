namespace ChingSerials.Core.Processing;

public sealed class IdleTimeoutPacketFramer : IPacketFramer
{
    private readonly TimeSpan _idleTimeout;
    private readonly int _maxFrameBytes;

    private byte[] _buffer;
    private int _length;
    private DateTimeOffset _pendingTimestamp;

    public IdleTimeoutPacketFramer(int idleTimeoutMs = 20, int maxFrameBytes = 4096)
    {
        if (idleTimeoutMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(idleTimeoutMs), "Idle timeout must be positive.");
        }

        if (maxFrameBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxFrameBytes), "MaxFrameBytes must be positive.");
        }

        _idleTimeout = TimeSpan.FromMilliseconds(idleTimeoutMs);
        _maxFrameBytes = maxFrameBytes;
        _buffer = new byte[Math.Min(maxFrameBytes, 512)];
    }

    public bool HasPendingData => _length > 0;

    public TimeSpan? NextFlushDelay => _length > 0 ? _idleTimeout : null;

    public void Feed(ReadOnlySpan<byte> chunk, DateTimeOffset timestamp, Action<ReadOnlyMemory<byte>, DateTimeOffset> emit)
    {
        ArgumentNullException.ThrowIfNull(emit);

        var remaining = chunk;
        while (!remaining.IsEmpty)
        {
            if (_length == 0)
            {
                _pendingTimestamp = timestamp;
            }

            var space = _maxFrameBytes - _length;
            var toCopy = Math.Min(space, remaining.Length);
            EnsureCapacity(_length + toCopy);

            remaining[..toCopy].CopyTo(_buffer.AsSpan(_length, toCopy));
            _length += toCopy;
            remaining = remaining[toCopy..];

            if (_length >= _maxFrameBytes)
            {
                EmitBuffered(emit);
            }
        }
    }

    public void Flush(Action<ReadOnlyMemory<byte>, DateTimeOffset> emit)
    {
        ArgumentNullException.ThrowIfNull(emit);

        if (_length == 0)
        {
            return;
        }

        EmitBuffered(emit);
    }

    public void Reset() => _length = 0;

    private void EnsureCapacity(int required)
    {
        if (required <= _buffer.Length)
        {
            return;
        }

        var newSize = Math.Min(_maxFrameBytes, Math.Max(_buffer.Length * 2, required));
        Array.Resize(ref _buffer, newSize);
    }

    private void EmitBuffered(Action<ReadOnlyMemory<byte>, DateTimeOffset> emit)
    {
        var payload = new byte[_length];
        Buffer.BlockCopy(_buffer, 0, payload, 0, _length);
        var ts = _pendingTimestamp;
        _length = 0;
        emit(payload, ts);
    }
}
