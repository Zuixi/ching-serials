namespace ChingSerials.Core;

public enum FrameDirection : byte
{
    Rx = 0,
    Tx = 1,
    Marker = 2,
}

/// <summary>
/// TX/Marker provenance. <see cref="Unknown"/> is the default for RX, system markers, and legacy
/// frames; <see cref="User"/> is manual input; <see cref="Automation"/> is built-in automation;
/// <see cref="Mcp"/> is an agent-originated, workspace-arbitrated write or agent note marker.
/// </summary>
public enum FrameOrigin : byte
{
    Unknown = 0,
    User = 1,
    Automation = 2,
    Mcp = 3,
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
    byte ChannelId = BusChannelIds.Default,
    FrameOrigin Origin = FrameOrigin.Unknown);
