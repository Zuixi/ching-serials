namespace ChingSerials.Core.Processing;

public sealed class ImmediatePacketFramer : IPacketFramer
{
    private readonly int _maxFrameBytes;

    public ImmediatePacketFramer(int maxFrameBytes = 4096)
    {
        if (maxFrameBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxFrameBytes), "MaxFrameBytes must be positive.");
        }

        _maxFrameBytes = maxFrameBytes;
    }

    public bool HasPendingData => false;

    public TimeSpan? NextFlushDelay => null;

    public void Feed(ReadOnlySpan<byte> chunk, DateTimeOffset timestamp, Action<ReadOnlyMemory<byte>, DateTimeOffset> emit)
    {
        ArgumentNullException.ThrowIfNull(emit);

        var remaining = chunk;
        while (!remaining.IsEmpty)
        {
            var size = Math.Min(remaining.Length, _maxFrameBytes);
            var payload = remaining[..size].ToArray();
            emit(payload, timestamp);
            remaining = remaining[size..];
        }
    }

    public void Flush(Action<ReadOnlyMemory<byte>, DateTimeOffset> emit) => ArgumentNullException.ThrowIfNull(emit);

    public void Reset()
    {
    }
}
