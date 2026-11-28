namespace ChingSerials.Core.Processing;

public interface IPacketFramer
{
    bool HasPendingData { get; }

    TimeSpan? NextFlushDelay { get; }

    void Feed(ReadOnlySpan<byte> chunk, DateTimeOffset timestamp, Action<ReadOnlyMemory<byte>, DateTimeOffset> emit);

    void Flush(Action<ReadOnlyMemory<byte>, DateTimeOffset> emit);

    void Reset();
}
