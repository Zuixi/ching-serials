namespace ChingSerials.Core.Processing;

public static class PacketFramerFactory
{
    public static IPacketFramer Create(FramingOptions options, ReceiveViewMode activeViewMode)
    {
        ArgumentNullException.ThrowIfNull(options);

        var effectiveMode = options.Mode == FramingMode.Auto
            ? (activeViewMode == ReceiveViewMode.Text ? FramingMode.Delimiter : FramingMode.IdleTimeout)
            : options.Mode;

        return effectiveMode switch
        {
            FramingMode.Delimiter => new DelimiterPacketFramer(
                options.DelimiterByte,
                options.TextFallbackTimeoutMs,
                options.MaxFrameBytes),
            FramingMode.IdleTimeout => new IdleTimeoutPacketFramer(
                options.IdleTimeoutMs,
                options.MaxFrameBytes),
            FramingMode.Immediate => new ImmediatePacketFramer(options.MaxFrameBytes),
            _ => throw new ArgumentOutOfRangeException(nameof(options), $"Unsupported framing mode: {options.Mode}."),
        };
    }
}
