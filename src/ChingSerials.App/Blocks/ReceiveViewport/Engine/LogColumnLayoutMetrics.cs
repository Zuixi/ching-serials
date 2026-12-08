namespace ChingSerials.App.Blocks.ReceiveViewport.Engine;

/// <summary>
/// Pure geometry calculator for ReceiveViewport gutter columns, payload wrap width,
/// and hover-copy action placement.
/// </summary>
public readonly record struct LogColumnLayoutMetrics(
    double LeftPadding,
    double RightPadding,
    double ColumnGap,
    double TimestampX,
    double TimestampWidth,
    double BadgeX,
    double BadgeWidth,
    double McpBadgeWidth,
    double PayloadX,
    double PayloadWrapWidth,
    double CopyButtonWidth,
    double CopyButtonHeight,
    double RowVerticalPadding,
    double LineHeight,
    double CharAdvance)
{
    public const double DefaultLeftPadding = 14.0;
    public const double DefaultRightPadding = 14.0;
    public const double DefaultColumnGap = 8.0;
    public const double DefaultCopyButtonWidth = 26.0;
    public const double DefaultCopyButtonHeight = 22.0;
    public const double DefaultRowVerticalPadding = 2.0;

    public bool ShowTimestamps => TimestampWidth > 0.0;

    public bool IsInGutter(double viewportX) => viewportX < PayloadX;

    public double ToPayloadLocalX(double viewportX, double horizontalScrollOffset) =>
        viewportX + horizontalScrollOffset - PayloadX;

    public static LogColumnLayoutMetrics Compute(
        double viewportWidth,
        bool showTimestamps,
        bool isBusMonitor,
        double charAdvance,
        double lineHeight,
        double maxBusBadgeWidth = 0.0)
    {
        var safeChar = Math.Max(4.0, charAdvance);
        var safeLine = Math.Max(10.0, lineHeight);

        var timestampX = DefaultLeftPadding;
        // "HH:mm:ss.fff" = 12 monospace chars + small breathing room.
        var timestampWidth = showTimestamps ? Math.Ceiling((12.0 * safeChar) + 2.0) : 0.0;

        var badgeX = showTimestamps
            ? timestampX + timestampWidth + DefaultColumnGap
            : DefaultLeftPadding;

        // Standard "RX"/"TX"/"SYS" = 3 chars min (at least 34 DIP); bus monitor aliases may be wider.
        var minBadgeWidth = Math.Max(34.0, Math.Ceiling((3.0 * safeChar) + 4.0));
        var badgeWidth = isBusMonitor
            ? Math.Clamp(Math.Max(minBadgeWidth, maxBusBadgeWidth), minBadgeWidth, 120.0)
            : minBadgeWidth;

        // "[MCP]" = 5 chars + 4 DIP gap when present on a row.
        var mcpBadgeWidth = Math.Ceiling((5.0 * safeChar) + 4.0);

        var payloadX = badgeX + badgeWidth + DefaultColumnGap;
        var reservedRight = DefaultRightPadding + DefaultCopyButtonWidth + 4.0;
        var payloadWrapWidth = Math.Max(60.0, viewportWidth - payloadX - reservedRight);

        return new LogColumnLayoutMetrics(
            LeftPadding: DefaultLeftPadding,
            RightPadding: DefaultRightPadding,
            ColumnGap: DefaultColumnGap,
            TimestampX: timestampX,
            TimestampWidth: timestampWidth,
            BadgeX: badgeX,
            BadgeWidth: badgeWidth,
            McpBadgeWidth: mcpBadgeWidth,
            PayloadX: payloadX,
            PayloadWrapWidth: payloadWrapWidth,
            CopyButtonWidth: DefaultCopyButtonWidth,
            CopyButtonHeight: DefaultCopyButtonHeight,
            RowVerticalPadding: DefaultRowVerticalPadding,
            LineHeight: safeLine,
            CharAdvance: safeChar);
    }
}
