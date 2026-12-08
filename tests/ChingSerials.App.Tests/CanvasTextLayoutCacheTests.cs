using ChingSerials.App.Blocks.ReceiveViewport;
using ChingSerials.App.Blocks.ReceiveViewport.Engine;
using ChingSerials.App.Blocks.ReceiveViewport.Rendering;
using ChingSerials.Core;
using ChingSerials.Core.Processing;
using Microsoft.Graphics.Canvas;
using Microsoft.UI;
using Xunit;

namespace ChingSerials.App.Tests;

public sealed class CanvasTextLayoutCacheTests
{
    [Fact]
    public void GetOrCreate_NonWrappingMode_HitsCacheAcrossTimestampToggleAndViewportResize()
    {
        using var device = new CanvasDevice(forceSoftwareRenderer: true);
        using var typography = new CanvasTypography();
        using var cache = new CanvasTextLayoutCache();
        typography.Update(13.0, string.Empty, device);
        typography.EnsureFormats(device);

        var palette = CreateTestPalette();
        var hexItem = new RenderedFrameItem
        {
            SequenceId = 1,
            Direction = FrameDirection.Rx,
            TimestampText = "12:00:00.000",
            DirectionBadge = "RX",
            PlainText = "0000: 48 65 6C 6C 6F 20 57 6F 72 6C 64 | Hello World",
            WrapsPayload = false,
        };

        var metricsWithTs = LogColumnLayoutMetrics.Compute(
            viewportWidth: 900.0,
            showTimestamps: true,
            isBusMonitor: false,
            charAdvance: typography.CharAdvance,
            lineHeight: typography.LineHeight);
        var metricsWithoutTs = LogColumnLayoutMetrics.Compute(
            viewportWidth: 640.0,
            showTimestamps: false,
            isBusMonitor: false,
            charAdvance: typography.CharAdvance,
            lineHeight: typography.LineHeight);

        var first = cache.GetOrCreate(device, typography, hexItem, metricsWithTs, palette);
        var second = cache.GetOrCreate(device, typography, hexItem, metricsWithoutTs, palette);

        Assert.Same(first, second);
    }

    [Fact]
    public void GetOrCreate_WrappingMode_HitsWithinSubPixelToleranceAndRebuildsWhenWrapWidthChanges()
    {
        using var device = new CanvasDevice(forceSoftwareRenderer: true);
        using var typography = new CanvasTypography();
        using var cache = new CanvasTextLayoutCache();
        typography.Update(13.0, string.Empty, device);
        typography.EnsureFormats(device);

        var palette = CreateTestPalette();
        var textItem = new RenderedFrameItem
        {
            SequenceId = 2,
            Direction = FrameDirection.Rx,
            TimestampText = "12:00:00.001",
            DirectionBadge = "RX",
            PlainText = "This is a wrapping serial log payload line that reflows when timestamps toggle.",
            WrapsPayload = true,
        };

        var metricsWithTs = LogColumnLayoutMetrics.Compute(
            viewportWidth: 420.0,
            showTimestamps: true,
            isBusMonitor: false,
            charAdvance: typography.CharAdvance,
            lineHeight: typography.LineHeight);
        var metricsTinyDelta = metricsWithTs with { PayloadWrapWidth = metricsWithTs.PayloadWrapWidth + 0.02 };
        var metricsWithoutTs = LogColumnLayoutMetrics.Compute(
            viewportWidth: 420.0,
            showTimestamps: false,
            isBusMonitor: false,
            charAdvance: typography.CharAdvance,
            lineHeight: typography.LineHeight);

        var initial = cache.GetOrCreate(device, typography, textItem, metricsWithTs, palette);
        var withinTolerance = cache.GetOrCreate(device, typography, textItem, metricsTinyDelta, palette);
        Assert.Same(initial, withinTolerance);

        var afterTimestampToggle = cache.GetOrCreate(device, typography, textItem, metricsWithoutTs, palette);
        Assert.NotSame(initial, afterTimestampToggle);
    }

    [Fact]
    public void GetOrCreate_AnsiRunsChangeWithSamePlainTextReference_RebuildsWithoutExplicitInvalidate()
    {
        using var device = new CanvasDevice(forceSoftwareRenderer: true);
        using var typography = new CanvasTypography();
        using var cache = new CanvasTextLayoutCache();
        typography.Update(13.0, string.Empty, device);
        typography.EnsureFormats(device);

        var palette = CreateTestPalette();
        const string sharedPlainText = "OK";
        var metrics = LogColumnLayoutMetrics.Compute(
            viewportWidth: 600.0,
            showTimestamps: true,
            isBusMonitor: false,
            charAdvance: typography.CharAdvance,
            lineHeight: typography.LineHeight);

        var withAnsi = new RenderedFrameItem
        {
            SequenceId = 3,
            Direction = FrameDirection.Rx,
            TimestampText = "12:00:00.002",
            DirectionBadge = "RX",
            PlainText = sharedPlainText,
            AnsiRuns = new AnsiTextRun[]
            {
                new(sharedPlainText, AnsiStandardColor.Green, AnsiStandardColor.Default, false, false, false),
            },
            WrapsPayload = true,
        };
        var withoutAnsi = new RenderedFrameItem
        {
            SequenceId = 3,
            Direction = FrameDirection.Rx,
            TimestampText = "12:00:00.002",
            DirectionBadge = "RX",
            PlainText = sharedPlainText,
            AnsiRuns = null,
            WrapsPayload = true,
        };

        var coloredLayout = cache.GetOrCreate(device, typography, withAnsi, metrics, palette);
        var plainLayout = cache.GetOrCreate(device, typography, withoutAnsi, metrics, palette);
        Assert.NotSame(coloredLayout, plainLayout);

        // Explicit Invalidate (theme palette / typography change) also forces rebuild.
        cache.Invalidate();
        var afterInvalidate = cache.GetOrCreate(device, typography, withoutAnsi, metrics, palette);
        Assert.NotSame(plainLayout, afterInvalidate);
    }

    private static LogCanvasThemePalette CreateTestPalette() =>
        new()
        {
            Surface = Colors.Black,
            PrimaryText = Colors.White,
            TimestampText = Colors.Gray,
            RxBadge = Colors.LightBlue,
            TxBadge = Colors.LightGreen,
            MarkerBadge = Colors.Yellow,
            ChannelABadge = Colors.Cyan,
            ChannelBBadge = Colors.Magenta,
            HoverRow = Colors.DimGray,
            SelectedRow = Colors.DarkSlateBlue,
            SelectionFill = Colors.RoyalBlue,
            SearchRowHighlight = Colors.DarkGoldenrod,
            SearchInlineHighlight = Colors.Gold,
            IsHighContrast = false,
            AnsiColors = new Dictionary<AnsiStandardColor, Windows.UI.Color>
            {
                [AnsiStandardColor.Green] = Colors.LimeGreen,
            },
        };
}
