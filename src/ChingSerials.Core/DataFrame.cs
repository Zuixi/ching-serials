namespace ChingSerials.Core;

public enum FrameDirection : byte
{
    Rx = 0,
    Tx = 1,
    Marker = 2,
}

public readonly record struct DataFrame(
    long SequenceId,
    DateTimeOffset Timestamp,
    FrameDirection Direction,
    ReadOnlyMemory<byte> Payload);
