namespace ChingSerials.Core;

public enum FrameDirection : byte
{
    Rx = 0,
    Tx = 1,
    Marker = 2,
}

public static class BusChannelIds
{
    public const byte Default = 0;
    public const byte ChannelA = 1;
    public const byte ChannelB = 2;
}

public readonly record struct DataFrame(
    long SequenceId,
    DateTimeOffset Timestamp,
    FrameDirection Direction,
    ReadOnlyMemory<byte> Payload,
    byte ChannelId = BusChannelIds.Default);
